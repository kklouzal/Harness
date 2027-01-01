using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;

// Error bodies are untrusted and can echo private input or credentials. Only
// allowlisted codes and the native context-size numeric contract survive here.
internal sealed class EmbeddingProviderFailure : ProviderUnavailableException
{
    internal HttpStatusCode Status { get; }
    internal string ErrorCode { get; }
    internal int? ContextLimit { get; }
    internal long? RequestedTokens { get; }
    // The server named its limit as OpenAI does (error.code), as ProviderOne. It has no route that tokenizes for its
    // embedding model, so a too long input is split as text; a llama.cpp server's refusal leads to its own tokenizer.
    internal bool SplitAsText { get; }
    // A request-size rejection never succeeds by repetition, whatever its status.
    internal bool Transient => ErrorCode != "context_exceeded"
        && (Status is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests || (int)Status >= 500);

    private EmbeddingProviderFailure(HttpStatusCode status, string code, int? limit, long? tokens, bool splitAsText)
        : base($"Embedding provider rejected the request (HTTP {(int)status}; {code})"
            + (limit is int maximum && tokens is long count ? $"; input tokens {count}, context limit {maximum}." : "."))
        => (Status, ErrorCode, ContextLimit, RequestedTokens, SplitAsText) = (status, code, limit, tokens, splitAsText);

    internal static EmbeddingProviderFailure FromBody(HttpStatusCode status, byte[] body)
    {
        var code = $"http_{(int)status}";
        int? limit = null;
        long? tokens = null;
        var splitAsText = false;
        try
        {
            using var json = JsonDocument.Parse(body, new JsonDocumentOptions { MaxDepth = 8, AllowDuplicateProperties = false });
            if (json.RootElement.ValueKind == JsonValueKind.Object
                && json.RootElement.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object
                && error.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String
                && type.GetString() is "exceed_context_size_error" or "context_length_exceeded")
            {
                code = "context_exceeded";
                if (error.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.String
                    && message.GetString() is { Length: <= 1000 } text)
                {
                    var match = Regex.Match(text, @"\Arequest \(([0-9]+) tokens\) exceeds the available context size \(([0-9]+) tokens\)",
                        RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(20));
                    if (match.Success && long.TryParse(match.Groups[1].Value, out var requested)
                        && int.TryParse(match.Groups[2].Value, out var maximum) && requested >= maximum
                        && maximum is > 0 and <= HarnessProviderLimits.MaxEmbeddingInputTokens && requested <= ProviderTelemetryContract.MaxJsonSafeInteger)
                        (tokens, limit) = (requested, maximum);
                }
            }
            else if (json.RootElement.ValueKind == JsonValueKind.Object
                && json.RootElement.TryGetProperty("error", out var named) && named.ValueKind == JsonValueKind.Object
                && named.TryGetProperty("code", out var namedCode) && namedCode.ValueKind == JsonValueKind.String
                && namedCode.GetString() == "context_length_exceeded")
            {
                (code, splitAsText) = ("context_exceeded", true);
                if (named.TryGetProperty("message", out var namedMessage) && namedMessage.ValueKind == JsonValueKind.String
                    && namedMessage.GetString() is { Length: <= 1000 } namedText)
                {
                    var match = Regex.Match(namedText, @"maximum context length is ([0-9]+) tokens for this model; input(?:\[[0-9]+\])? has ([0-9]+)\z",
                        RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(20));
                    if (match.Success && int.TryParse(match.Groups[1].Value, out var maximum)
                        && long.TryParse(match.Groups[2].Value, out var requested) && requested > maximum
                        && maximum is > 0 and <= HarnessProviderLimits.MaxEmbeddingInputTokens && requested <= ProviderTelemetryContract.MaxJsonSafeInteger)
                        (tokens, limit) = (requested, maximum);
                }
            }
            // llama.cpp rejects a non-causal (embedding) input that exceeds its physical
            // batch with a generic 500 server_error before its context check. The whole
            // input must fit one batch, so that batch size is the native window bound.
            else if ((int)status == 500 && json.RootElement.ValueKind == JsonValueKind.Object
                && json.RootElement.TryGetProperty("error", out var batchError) && batchError.ValueKind == JsonValueKind.Object
                && batchError.TryGetProperty("type", out var batchType) && batchType.ValueKind == JsonValueKind.String
                && batchType.GetString() == "server_error"
                && batchError.TryGetProperty("message", out var batchMessage) && batchMessage.ValueKind == JsonValueKind.String
                && batchMessage.GetString() is { Length: <= 1000 } batchText)
            {
                var match = Regex.Match(batchText,
                    @"\Ainput \(([0-9]+) tokens\) is too large to process\. increase the physical batch size \(current batch size: ([0-9]+)\)\z",
                    RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(20));
                if (match.Success && long.TryParse(match.Groups[1].Value, out var requested)
                    && int.TryParse(match.Groups[2].Value, out var batch) && requested > batch
                    && batch is > 1 and <= HarnessProviderLimits.MaxEmbeddingInputTokens
                    && requested <= ProviderTelemetryContract.MaxJsonSafeInteger)
                    (code, tokens, limit) = ("context_exceeded", requested, batch);
            }
        }
        catch (Exception exception) when (exception is JsonException or RegexMatchTimeoutException or InvalidOperationException) { }
        return new(status, code, limit, tokens, splitAsText);
    }
}

// A vector width that differs from the configured profile almost always means the
// endpoint now serves another model. Retrying cannot succeed until configuration changes.
internal sealed class EmbeddingDimensionMismatchException(int actualDimensions, int expectedDimensions)
    : ProviderProtocolException(
        $"Embedding provider returned an embedding with {actualDimensions} dimensions; expected {expectedDimensions}.")
{
    internal int ActualDimensions { get; } = actualDimensions;
    internal int ExpectedDimensions { get; } = expectedDimensions;
}
