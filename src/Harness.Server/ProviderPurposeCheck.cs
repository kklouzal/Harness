/// <summary>
/// What one tiny real request showed about a purpose other than conversations. <see cref="Detail"/> says in fixed words
/// what is wrong and names the model asked for; nothing a server sent is repeated.
/// </summary>
internal sealed record ProviderPurposeResult(string Purpose, string Model, string Status, string? Detail = null, int? Dimensions = null)
{
    internal const string Ready = "ready";
    // The server answered that it does not do this: repeating the request changes nothing until somebody changes a setting.
    internal const string Refused = "refused";
    // No answer, or a failure of its own: it may work later.
    internal const string Unavailable = "unavailable";
}

/// <summary>
/// Asks a provider's server whether it really serves embeddings and reranking, with one tiny request each: neither its
/// health route nor its model list says so. The embedding answer also tells the vector's number of dimensions, which
/// nobody has to type (docs/providers.md#embedding-dimensions).
/// </summary>
internal sealed class ProviderPurposeCheck(
    string connectionString,
    ProviderAdapterCatalog providerAdapters,
    MemoryIndexWakeSignal indexWake,
    ILogger<ProviderPurposeCheck> logger)
{
    private const string ProbeText = "Harness provider check.";
    internal static readonly TimeSpan Limit = TimeSpan.FromSeconds(15);

    /// <summary>One result for each of the two purposes the provider is used for; none for a provider that only chats.</summary>
    internal async Task<IReadOnlyList<ProviderPurposeResult>> CheckAsync(ProviderConfig provider, CancellationToken cancellationToken)
    {
        var checks = new List<Task<ProviderPurposeResult>>(2);
        if (Serves(provider, ProviderPurpose.Embedding)) checks.Add(CheckEmbeddingsAsync(provider, cancellationToken));
        if (Serves(provider, ProviderPurpose.Reranking)) checks.Add(CheckRerankingAsync(provider, cancellationToken));
        return await Task.WhenAll(checks);
    }

    /// <summary>
    /// After a save: finds out the dimensions of a new, or newly addressed, embedding model. A server that cannot be
    /// reached costs only its health check, and nothing here can undo the save: they are found out at the next check or
    /// the first use (<see cref="EmbeddingSpaceGuard"/>). Returns them when they are known.
    /// </summary>
    internal async Task<int?> FindDimensionsAfterSaveAsync(ProviderConfig saved, CancellationToken cancellationToken)
    {
        if (!Serves(saved, ProviderPurpose.Embedding)) return saved.EmbeddingDimensions;
        try
        {
            var health = await providerAdapters.ResolveCapability<IProviderHealthCapability>(saved.Type).GetHealthAsync(saved, cancellationToken);
            if (health.State == ProviderHealthState.Reachable)
                return (await CheckEmbeddingsAsync(saved, cancellationToken, justSaved: true)).Dimensions;
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            if (logger.IsEnabled(LogLevel.Warning))
                logger.LogWarning("The embedding dimensions of provider {ProviderId} could not be found out after it was saved ({ExceptionType})",
                    saved.Id, exception.GetType().Name);
        }
        return saved.EmbeddingDimensions;
    }

    /// <summary>Asks for one vector and stores its number of dimensions when it is not the stored one.</summary>
    internal async Task<ProviderPurposeResult> CheckEmbeddingsAsync(ProviderConfig provider, CancellationToken cancellationToken, bool justSaved = false)
    {
        var dimensions = 0;
        var result = await AskAsync(provider, ProviderPurpose.Embedding, async token => dimensions = await MeasureDimensionsAsync(
            providerAdapters.ResolveCapability<IProviderEmbeddingCapability>(provider.Type), provider, token), cancellationToken);
        if (result.Status != ProviderPurposeResult.Ready) return result with { Dimensions = provider.EmbeddingDimensions };
        if (dimensions != provider.EmbeddingDimensions
            && await EmbeddingSpaceGuard.RecordAsync(connectionString, provider, dimensions,
                anotherModel: !justSaved && provider.EmbeddingDimensions is not null, cancellationToken) is not null)
        {
            if (provider.EmbeddingDimensions is { } before && !justSaved && logger.IsEnabled(LogLevel.Warning))
                logger.LogWarning("Embedding provider {ProviderId} now answers with {ObservedDimensions} dimensions instead of {ConfiguredDimensions}: another model answers under the same settings, so vectors made with it are made again.",
                    provider.Id, dimensions, before);
            indexWake.Signal();
        }
        return result with { Dimensions = dimensions };
    }

    private Task<ProviderPurposeResult> CheckRerankingAsync(ProviderConfig provider, CancellationToken cancellationToken) =>
        AskAsync(provider, ProviderPurpose.Reranking, token => providerAdapters.ResolveCapability<IProviderRerankingCapability>(provider.Type)
            .RerankAsync(provider.For(ProviderPurpose.Reranking), ProbeText, [ProbeText], token), cancellationToken);

    private bool Serves(ProviderConfig provider, ProviderPurpose purpose) =>
        providerAdapters.TryGetDescriptor(provider.Type, out var descriptor) && descriptor.OffersUseFor && descriptor.Supports(purpose, provider.UseFor);

    /// <summary>
    /// The number of dimensions of one real vector. A number that is not known yet is asked for as 1, which every embedding
    /// model contradicts with its own.
    /// </summary>
    internal static async Task<int> MeasureDimensionsAsync(IProviderEmbeddingCapability embedding, ProviderConfig provider, CancellationToken cancellationToken)
    {
        var expected = provider.EmbeddingDimensions ?? 1;
        try
        {
            await embedding.EmbedAsync(provider.For(ProviderPurpose.Embedding), ProbeText, expected, cancellationToken);
            return expected;
        }
        catch (EmbeddingDimensionMismatchException answered)
        {
            return ProviderResultContract.ValidateEmbeddingDimensions(answered.ActualDimensions);
        }
    }

    private static async Task<ProviderPurposeResult> AskAsync(ProviderConfig provider, ProviderPurpose purpose, Func<CancellationToken, Task> ask,
        CancellationToken cancellationToken)
    {
        var name = purpose == ProviderPurpose.Embedding ? "embedding" : "reranking";
        var model = provider.For(purpose).Model;
        var limit = provider.RequestTimeout < Limit ? provider.RequestTimeout : Limit;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(limit);
        try
        {
            await ask(timeout.Token);
            return new(name, model, ProviderPurposeResult.Ready);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested
            && exception is ProviderUnavailableException or ProviderProtocolException or OperationCanceledException)
        {
            var (status, detail) = Explain(exception, purpose, provider.Type, model, limit);
            return new(name, model, status, detail);
        }
    }

    internal static (string Status, string Detail) Explain(Exception exception, ProviderPurpose purpose, string providerType, string model, TimeSpan limit)
    {
        var (route, work, flag) = purpose == ProviderPurpose.Embedding
            ? ("/v1/embeddings", "embeddings", "--embeddings") : ("/v1/rerank", "reranking", "--reranking");
        int? status = exception switch
        {
            EmbeddingProviderFailure failure => (int)failure.Status,
            ProviderHttpStatusException refused => refused.StatusCode,
            _ => null
        };
        return status switch
        {
            401 or 403 => (ProviderPurposeResult.Refused, $"The server refused the credential for {route} (HTTP {status}). Check Authentication."),
            404 or 405 or 501 => (ProviderPurposeResult.Refused,
                $"The server has no {route} route, or does not know the model \"{model}\" (HTTP {status})."
                + (providerType == ProviderTypes.LlamaCpp ? $" A llama.cpp server must be started with {flag}." : "")),
            429 => (ProviderPurposeResult.Unavailable, $"The server takes no more requests at the moment ({route}, HTTP 429)."),
            >= 500 => (ProviderPurposeResult.Unavailable, $"The server failed at {route} (HTTP {status}). Its model may still be loading; check the server."),
            not null => (ProviderPurposeResult.Refused, $"The server refused the request to {route} (HTTP {status}). The model \"{model}\" may not do {work}."),
            _ when exception is ProviderProtocolException => (ProviderPurposeResult.Refused,
                $"The answer from {route} is not usable for {work}. The model \"{model}\" may not do {work}."),
            _ when exception is OperationCanceledException || exception.InnerException is OperationCanceledException or TimeoutException =>
                (ProviderPurposeResult.Unavailable, FormattableString.Invariant($"The server did not answer {route} within {limit.TotalSeconds:0.###} s. It may be loading the model.")),
            _ => (ProviderPurposeResult.Unavailable, $"The server could not be reached at {route}.")
        };
    }
}
