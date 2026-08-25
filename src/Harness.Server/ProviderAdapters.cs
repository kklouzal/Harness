using System.Text.Json;

internal interface IProviderAdapter
{
    string ProviderType { get; }

    Task<ProviderMetadata> GetMetadataAsync(
        ProviderConfig provider,
        CancellationToken cancellationToken);

    Task<ProviderMetadata> GetOrchestrationMetadataAsync(
        ProviderConfig provider,
        CancellationToken cancellationToken);

    Task<string> GetStatusAsync(
        ProviderConfig provider,
        CancellationToken cancellationToken);

    Task<ProviderAdmission> GetAdmissionAsync(
        ProviderConfig provider,
        IReadOnlyList<object> messages,
        string toolChoice,
        CancellationToken cancellationToken);

    Task<int> CountPromptTokensAsync(
        ProviderConfig provider,
        IReadOnlyList<object> messages,
        CancellationToken cancellationToken);

    Task<int> CountPlainPromptTokensAsync(
        ProviderConfig provider,
        IReadOnlyList<object> messages,
        CancellationToken cancellationToken);

    Task<JsonDocument> CompleteNonStreamingAsync(
        ProviderConfig provider,
        IReadOnlyList<object> messages,
        int maxCompletionTokens,
        double? temperature,
        int maxResponseBytes,
        CancellationToken cancellationToken);

    Task<OpenAiChatStreamParser.ProviderTurn> CompleteChatAsync(
        ProviderConfig provider,
        IReadOnlyList<object> messages,
        int maxCompletionTokens,
        string toolChoice,
        Func<string, ValueTask> onContentDelta,
        Func<string, ValueTask> onReasoningDelta,
        CancellationToken cancellationToken,
        Action<int> onResponseBytes);
}

internal sealed class LlamaCppProviderAdapter(
    LlamaCppContextService contextService,
    ProviderStatusProbe statusProbe,
    OpenAiChatTransport chatTransport) : IProviderAdapter
{
    public string ProviderType => ProviderTypes.LlamaCpp;

    public Task<ProviderMetadata> GetMetadataAsync(
        ProviderConfig provider,
        CancellationToken cancellationToken) =>
        contextService.GetMetadataAsync(provider, cancellationToken);

    public async Task<ProviderMetadata> GetOrchestrationMetadataAsync(
        ProviderConfig provider,
        CancellationToken cancellationToken)
    {
        if (await statusProbe.GetStatusAsync(provider, cancellationToken) != "reachable")
            return new(
                new ProviderContextCapability("unavailable", null),
                new ProviderCompatibility("unavailable", "llama.cpp was unavailable."));
        var metadata = await contextService.GetMetadataAsync(provider, cancellationToken);
        if (!await contextService.HasLlamaCppCompletionCapabilityAsync(provider, cancellationToken))
            return metadata with
            {
                Compatibility = new ProviderCompatibility(
                    "incompatible", "The configured llama.cpp model does not advertise completion capability.")
            };
        return metadata;
    }

    public Task<string> GetStatusAsync(
        ProviderConfig provider,
        CancellationToken cancellationToken) =>
        statusProbe.GetStatusAsync(provider, cancellationToken);

    public Task<ProviderAdmission> GetAdmissionAsync(
        ProviderConfig provider,
        IReadOnlyList<object> messages,
        string toolChoice,
        CancellationToken cancellationToken) =>
        contextService.GetAdmissionAsync(provider, messages, toolChoice, cancellationToken);

    public Task<int> CountPromptTokensAsync(
        ProviderConfig provider,
        IReadOnlyList<object> messages,
        CancellationToken cancellationToken) =>
        contextService.CountPromptTokensAsync(provider, messages, cancellationToken);

    public Task<int> CountPlainPromptTokensAsync(
        ProviderConfig provider,
        IReadOnlyList<object> messages,
        CancellationToken cancellationToken) =>
        contextService.CountPlainPromptTokensAsync(provider, messages, cancellationToken);

    public Task<JsonDocument> CompleteNonStreamingAsync(
        ProviderConfig provider,
        IReadOnlyList<object> messages,
        int maxCompletionTokens,
        double? temperature,
        int maxResponseBytes,
        CancellationToken cancellationToken) =>
        chatTransport.CompleteNonStreamingAsync(
            provider, messages, maxCompletionTokens, temperature, maxResponseBytes, cancellationToken);

    public Task<OpenAiChatStreamParser.ProviderTurn> CompleteChatAsync(
        ProviderConfig provider,
        IReadOnlyList<object> messages,
        int maxCompletionTokens,
        string toolChoice,
        Func<string, ValueTask> onContentDelta,
        Func<string, ValueTask> onReasoningDelta,
        CancellationToken cancellationToken,
        Action<int> onResponseBytes) =>
        chatTransport.CompleteStreamingAsync(
            provider,
            messages,
            maxCompletionTokens,
            toolChoice,
            onContentDelta,
            onReasoningDelta,
            cancellationToken,
            onResponseBytes);
}

internal sealed class VllmProviderAdapter(
    LlamaCppContextService contextService,
    ProviderStatusProbe statusProbe,
    OpenAiChatTransport chatTransport) : IProviderAdapter
{
    public string ProviderType => ProviderTypes.Vllm;

    public Task<ProviderMetadata> GetMetadataAsync(ProviderConfig provider, CancellationToken cancellationToken) =>
        contextService.GetVllmMetadataAsync(provider, cancellationToken);

    public async Task<ProviderMetadata> GetOrchestrationMetadataAsync(
        ProviderConfig provider,
        CancellationToken cancellationToken)
    {
        if (await statusProbe.GetStatusAsync(provider, cancellationToken) != "reachable")
            return new(
                new ProviderContextCapability("unavailable", null),
                new ProviderCompatibility("unavailable", "vLLM was unavailable."));
        return await contextService.GetVllmMetadataAsync(provider, cancellationToken);
    }

    public Task<string> GetStatusAsync(ProviderConfig provider, CancellationToken cancellationToken) =>
        statusProbe.GetStatusAsync(provider, cancellationToken);

    public Task<ProviderAdmission> GetAdmissionAsync(
        ProviderConfig provider,
        IReadOnlyList<object> messages,
        string toolChoice,
        CancellationToken cancellationToken) =>
        contextService.GetVllmAdmissionAsync(provider, messages, toolChoice, cancellationToken);

    public Task<int> CountPromptTokensAsync(
        ProviderConfig provider,
        IReadOnlyList<object> messages,
        CancellationToken cancellationToken) =>
        contextService.CountVllmPromptTokensAsync(provider, messages, "auto", cancellationToken);

    public Task<int> CountPlainPromptTokensAsync(
        ProviderConfig provider,
        IReadOnlyList<object> messages,
        CancellationToken cancellationToken) =>
        contextService.CountPlainVllmPromptTokensAsync(provider, messages, cancellationToken);

    public Task<JsonDocument> CompleteNonStreamingAsync(
        ProviderConfig provider,
        IReadOnlyList<object> messages,
        int maxCompletionTokens,
        double? temperature,
        int maxResponseBytes,
        CancellationToken cancellationToken) =>
        chatTransport.CompleteNonStreamingAsync(
            provider, messages, maxCompletionTokens, temperature, maxResponseBytes, cancellationToken);

    public Task<OpenAiChatStreamParser.ProviderTurn> CompleteChatAsync(
        ProviderConfig provider,
        IReadOnlyList<object> messages,
        int maxCompletionTokens,
        string toolChoice,
        Func<string, ValueTask> onContentDelta,
        Func<string, ValueTask> onReasoningDelta,
        CancellationToken cancellationToken,
        Action<int> onResponseBytes) =>
        chatTransport.CompleteStreamingAsync(
            provider, messages, maxCompletionTokens, toolChoice,
            onContentDelta, onReasoningDelta, cancellationToken, onResponseBytes);
}

internal sealed class ProviderAdapterCatalog
{
    private readonly IReadOnlyDictionary<string, IProviderAdapter> _adapters;
    private readonly IReadOnlyDictionary<string, IProviderTurnExecutor> _turnExecutors;

    public ProviderAdapterCatalog(
        LlamaCppProviderAdapter llamaCpp,
        VllmProviderAdapter vllm,
        CodexProviderAdapter? codex = null)
    {
        _adapters = new Dictionary<string, IProviderAdapter>(StringComparer.Ordinal)
        {
            [ProviderTypes.LlamaCpp] = llamaCpp,
            [ProviderTypes.Vllm] = vllm
        };
        var turnExecutors = new Dictionary<string, IProviderTurnExecutor>(StringComparer.Ordinal)
        {
            [ProviderTypes.LlamaCpp] = new OpenAiHttpProviderTurnExecutor(llamaCpp),
            [ProviderTypes.Vllm] = new OpenAiHttpProviderTurnExecutor(vllm)
        };
        if (codex is not null)
            turnExecutors[ProviderTypes.Codex] = codex;
        _turnExecutors = turnExecutors;
    }

    internal IProviderAdapter Resolve(string providerType)
    {
        if (!_adapters.TryGetValue(providerType, out var adapter))
        {
            throw new UnsupportedProviderTypeException(providerType);
        }

        return adapter;
    }

    internal IProviderTurnExecutor ResolveTurnExecutor(string providerType)
    {
        if (!_turnExecutors.TryGetValue(providerType, out var executor))
            throw new UnsupportedProviderTypeException(providerType);
        return executor;
    }
}

internal sealed class UnsupportedProviderTypeException(string providerType)
    : InvalidOperationException($"Provider type '{providerType}' is not supported.");
