internal enum ProviderPurpose
{
    Chat,
    Compaction,
    MemoryCurator,
    Embedding
}

[Flags]
internal enum ProviderCapabilities
{
    None = 0,
    Chat = 1 << 0,
    Streaming = 1 << 1,
    Tools = 1 << 2,
    RequiredToolChoice = 1 << 3,
    Reasoning = 1 << 4,
    NativeContinuation = 1 << 5,
    PromptMetrics = 1 << 6,
    TextCompletion = 1 << 7,
    Embeddings = 1 << 8,
    ModelCatalog = 1 << 9,
    Health = 1 << 10,
    Authentication = 1 << 11,
    DeferredToolExecution = 1 << 12,
    InlineToolExecution = 1 << 13,
    InteractiveAuthentication = 1 << 14
}

internal sealed record ProviderPluginDescriptor(
    string Type,
    string DisplayName,
    ProviderCapabilities Capabilities,
    bool RequiresBaseUrl,
    bool SupportsEmbeddingDimensions)
{
    internal bool Supports(ProviderCapabilities capability) =>
        (Capabilities & capability) == capability;

    internal bool Supports(ProviderPurpose purpose) => purpose switch
    {
        ProviderPurpose.Chat =>
            Supports(ProviderCapabilities.Chat | ProviderCapabilities.Tools)
            && (Supports(ProviderCapabilities.InlineToolExecution)
                || Supports(ProviderCapabilities.DeferredToolExecution)
                && Supports(ProviderCapabilities.PromptMetrics)),
        ProviderPurpose.Compaction =>
            Supports(ProviderCapabilities.PromptMetrics |
                     ProviderCapabilities.TextCompletion),
        ProviderPurpose.MemoryCurator => Supports(ProviderCapabilities.TextCompletion),
        ProviderPurpose.Embedding => Supports(ProviderCapabilities.Embeddings),
        _ => false
    };
}

internal interface IProviderPlugin
{
    ProviderPluginDescriptor Descriptor { get; }
}

internal interface IProviderChatCapability
{
    IProviderTurnExecutor TurnExecutor { get; }
}

internal interface IProviderStreamingChatCapability;
internal interface IProviderRequiredToolChoiceCapability;
internal interface IProviderReasoningCapability;
internal interface IProviderNativeContinuationCapability;
internal interface IProviderDeferredToolExecutionCapability;
internal interface IProviderInlineToolExecutionCapability;

internal sealed record ProviderAuthenticationStatus(
    bool Authenticated,
    string? AccountType,
    string? DisplayIdentifier = null,
    string? PlanType = null,
    bool? UsesManagedCredentials = null,
    bool? RequiresProviderAuthentication = null);

internal interface IProviderAuthenticationCapability
{
    Task<ProviderAuthenticationStatus> GetAuthenticationStatusAsync(
        ProviderConfig provider,
        CancellationToken cancellationToken);
}

internal sealed record ProviderAuthenticationChallenge(
    string LoginId,
    string VerificationUrl,
    string UserCode,
    DateTimeOffset ExpiresAt);

internal enum ProviderAuthenticationCompletionState
{
    Pending,
    Succeeded,
    Failed,
    Unavailable,
    Expired
}

internal sealed record ProviderAuthenticationCompletion(
    ProviderAuthenticationCompletionState State,
    DateTimeOffset ExpiresAt);

internal interface IProviderInteractiveAuthenticationCapability
{
    Task<ProviderAuthenticationStatus> GetAuthenticationStatusAsync(
        CancellationToken cancellationToken);
    Task<ProviderAuthenticationChallenge> StartAuthenticationAsync(
        CancellationToken cancellationToken);
    Task<ProviderAuthenticationCompletion> PollAuthenticationAsync(
        string loginId,
        TimeSpan wait,
        CancellationToken cancellationToken);
}

internal interface IProviderAuthenticationReconciler
{
    string ProviderType { get; }
    Task ReconcileAsync(Guid ownerUserId, CancellationToken cancellationToken);
}

internal sealed class ProviderAuthenticationCapacityException(Exception innerException)
    : Exception("Too many provider authentication sessions are active.", innerException);
internal sealed class ProviderAuthenticationSessionNotFoundException(Exception innerException)
    : Exception("Provider authentication session was not found.", innerException);

internal interface IProviderHealthCapability
{
    Task<(string Status, ProviderMetadata Metadata)> GetHealthAsync(
        ProviderConfig provider,
        CancellationToken cancellationToken);
}

internal interface IProviderPromptMetricsCapability
{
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

    Task<int> CountPlainPromptTokensAsync(
        ProviderConfig provider,
        IReadOnlyList<HarnessMessage> messages,
        CancellationToken cancellationToken);
}

internal interface IProviderTextCompletionCapability
{
    Task<HarnessTextCompletion> CompleteNonStreamingAsync(
        ProviderConfig provider,
        IReadOnlyList<HarnessMessage> messages,
        int maxCompletionTokens,
        double? temperature,
        int maxResponseBytes,
        CancellationToken cancellationToken);
}

internal interface IProviderCompactionCapability :
    IProviderPromptMetricsCapability,
    IProviderTextCompletionCapability;

internal interface IProviderToolAwareChatCapability
{
    Task<HarnessTurnResult> CompleteChatAsync(
        ProviderConfig provider,
        HarnessTurnRequest request,
        CancellationToken cancellationToken);
}

internal sealed record ProviderModel(
    string Id,
    int? ContextMaximum = null,
    string? Name = null,
    string? DisplayName = null,
    string? Description = null,
    IReadOnlyList<string>? InputModalities = null,
    IReadOnlyList<string>? SupportedReasoningEfforts = null,
    string? DefaultReasoningEffort = null,
    bool? SupportsPersonality = null,
    bool IsDefault = false);

internal interface IProviderModelCatalogCapability
{
    Task<IReadOnlyList<ProviderModel>> ListModelsAsync(
        ProviderConfig provider,
        CancellationToken cancellationToken);
}

internal interface IProviderEmbeddingCapability
{
    Task<float[]> EmbedAsync(
        ProviderConfig provider,
        string input,
        int expectedDimensions,
        CancellationToken cancellationToken);
}

internal static class HarnessToolChoiceExtensions
{
    internal static string ToWireValue(this HarnessToolChoice choice) => choice switch
    {
        HarnessToolChoice.Auto => "auto",
        HarnessToolChoice.Required => "required",
        _ => throw new ArgumentOutOfRangeException(nameof(choice))
    };
}

internal static class ProviderPluginDescriptors
{
    internal static readonly ProviderPluginDescriptor LlamaCpp = new(
        ProviderTypes.LlamaCpp,
        "llama.cpp",
        ProviderCapabilities.Chat | ProviderCapabilities.Streaming |
        ProviderCapabilities.Tools | ProviderCapabilities.DeferredToolExecution |
        ProviderCapabilities.RequiredToolChoice |
        ProviderCapabilities.PromptMetrics | ProviderCapabilities.TextCompletion |
        ProviderCapabilities.Embeddings | ProviderCapabilities.ModelCatalog |
        ProviderCapabilities.Health,
        RequiresBaseUrl: true,
        SupportsEmbeddingDimensions: true);

    internal static readonly ProviderPluginDescriptor Vllm = new(
        ProviderTypes.Vllm,
        "vLLM",
        ProviderCapabilities.Chat | ProviderCapabilities.Streaming |
        ProviderCapabilities.Tools | ProviderCapabilities.DeferredToolExecution |
        ProviderCapabilities.RequiredToolChoice |
        ProviderCapabilities.PromptMetrics | ProviderCapabilities.TextCompletion |
        ProviderCapabilities.Embeddings | ProviderCapabilities.ModelCatalog |
        ProviderCapabilities.Health,
        RequiresBaseUrl: true,
        SupportsEmbeddingDimensions: true);

    internal static readonly ProviderPluginDescriptor Codex = new(
        ProviderTypes.Codex,
        "Codex",
        ProviderCapabilities.Chat | ProviderCapabilities.Streaming |
        ProviderCapabilities.Tools | ProviderCapabilities.InlineToolExecution |
        ProviderCapabilities.Reasoning | ProviderCapabilities.NativeContinuation |
        ProviderCapabilities.ModelCatalog | ProviderCapabilities.Health |
        ProviderCapabilities.Authentication |
        ProviderCapabilities.InteractiveAuthentication,
        RequiresBaseUrl: false,
        SupportsEmbeddingDimensions: false);

    internal static IReadOnlyList<ProviderPluginDescriptor> All { get; } =
        [LlamaCpp, Vllm, Codex];

    internal static bool TryGet(string? type, out ProviderPluginDescriptor descriptor)
    {
        descriptor = All.FirstOrDefault(item =>
            string.Equals(item.Type, type, StringComparison.Ordinal))!;
        return descriptor is not null;
    }
}

internal sealed class ProviderPluginDescriptorCatalog
{
    private readonly Dictionary<string, ProviderPluginDescriptor> _descriptors;

    public ProviderPluginDescriptorCatalog(IEnumerable<ProviderPluginDescriptor> descriptors)
    {
        _descriptors = new(StringComparer.Ordinal);
        foreach (var descriptor in descriptors)
        {
            ValidateDescriptor(descriptor);
            if (!_descriptors.TryAdd(descriptor.Type, descriptor))
                throw new InvalidOperationException(
                    $"Provider plugin descriptor '{descriptor.Type}' was registered more than once.");
        }
        if (_descriptors.Count == 0)
            throw new InvalidOperationException("At least one provider plugin descriptor must be registered.");
    }

    internal IReadOnlyList<ProviderPluginDescriptor> All =>
        _descriptors.Values.OrderBy(item => item.Type).ToArray();

    internal bool TryGet(string? type, out ProviderPluginDescriptor descriptor)
    {
        if (type is not null && _descriptors.TryGetValue(type, out descriptor!))
            return true;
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
            && !descriptor.Supports(ProviderCapabilities.Chat))
            throw new InvalidOperationException(
                $"Provider plugin '{descriptor.Type}' requires Chat when NativeContinuation is advertised.");
        if ((descriptor.Supports(ProviderCapabilities.Streaming)
             || descriptor.Supports(ProviderCapabilities.Tools))
            && !descriptor.Supports(ProviderCapabilities.Chat))
            throw new InvalidOperationException(
                $"Provider plugin '{descriptor.Type}' requires Chat when Streaming or Tools is advertised.");
        if (descriptor.SupportsEmbeddingDimensions
            && !descriptor.Supports(ProviderCapabilities.Embeddings))
            throw new InvalidOperationException(
                $"Provider plugin '{descriptor.Type}' cannot configure embedding dimensions without Embeddings.");
    }
}
