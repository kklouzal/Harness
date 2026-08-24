internal interface IProviderAdapter
{
    string ProviderType { get; }

    Task<ProviderMetadata> GetMetadataAsync(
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

internal sealed class ProviderAdapterCatalog(LlamaCppProviderAdapter llamaCpp)
{
    private readonly IReadOnlyDictionary<string, IProviderAdapter> _adapters =
        new Dictionary<string, IProviderAdapter>(StringComparer.Ordinal)
        {
            [ProviderTypes.LlamaCpp] = llamaCpp
        };

    internal IProviderAdapter Resolve(string providerType)
    {
        if (!_adapters.TryGetValue(providerType, out var adapter))
        {
            throw new UnsupportedProviderTypeException(providerType);
        }

        return adapter;
    }
}

internal sealed class UnsupportedProviderTypeException(string providerType)
    : InvalidOperationException($"Provider type '{providerType}' is not supported.");
