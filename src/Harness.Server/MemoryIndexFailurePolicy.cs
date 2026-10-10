using System.Net;
using Npgsql;

internal sealed record MemoryIndexFailure(string Kind, string Code, bool Retryable, string Error);
internal static class MemoryIndexFailurePolicy
{
    internal const int MaxAttempts = 8;
    internal static MemoryIndexFailure Classify(Exception exception) => exception switch
    {
        EmbeddingProviderFailure error => new(error.Transient ? "transient"
            : error.Status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound
                ? "configuration" : "permanent", error.ErrorCode, error.Transient, error.Message),
        EmbeddingConfigurationFailure error => new("configuration", error.Code, false,
            "No usable default embedding provider is configured for this owner."),
        UnsupportedProviderCapabilityException => new("configuration", "unsupported_provider", false,
            "The default embedding provider does not support the required operation."),
        EmbeddingDimensionMismatchException error => new("configuration", "dimension_mismatch", false,
            $"The default embedding provider returned {error.ActualDimensions}-dimensional embeddings but is configured for "
            + $"{error.ExpectedDimensions}. Served-space verification adopts a confirmed new width and re-queues this source "
            + "automatically; otherwise restore the configured embedding model."),
        ProviderProtocolException => new("protocol", "invalid_response", false,
            "Embedding response or metadata did not satisfy the provider contract."),
        OperationCanceledException or TimeoutException => new("transient", "timeout", true,
            "Embedding operation timed out."),
        ProviderUnavailableException or HttpRequestException or IOException => new("transient", "transport", true,
            "Embedding transport is unavailable."),
        NpgsqlException { IsTransient: true } => new("transient", "storage", true,
            "Memory index storage is temporarily unavailable."),
        ArgumentException => new("permanent", "invalid_input", false,
            "Embedding input exceeds or violates the supported input contract."),
        _ => new("unexpected", "index_failure", false,
            "Memory index operation failed its storage or internal contract.")
    };
}
internal sealed class EmbeddingConfigurationFailure(string code) : InvalidOperationException(
    "No usable default embedding provider is configured for this owner.")
{
    internal string Code { get; } = code;
}
