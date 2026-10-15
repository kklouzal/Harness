using System.Text.Json;
using System.Text.Json.Serialization;

internal enum HarnessProviderProgressPhase
{
    InputProcessing
}

internal sealed record HarnessProviderProgress(
    HarnessProviderProgressPhase Phase,
    long TotalInputTokens,
    long CachedInputTokens,
    long ProcessedInputTokens,
    double ElapsedMilliseconds);

internal sealed record HarnessProviderMetrics(
    long? InputTokens = null,
    long? CachedInputTokens = null,
    long? OutputTokens = null,
    double? TimeToFirstTokenMilliseconds = null,
    double? QueueTimeMilliseconds = null,
    double? InputProcessingMilliseconds = null,
    double? GenerationMilliseconds = null,
    double? MeanInterTokenLatencyMilliseconds = null,
    double? InputTokensPerSecond = null,
    double? OutputTokensPerSecond = null,
    double? OverallOutputTokensPerSecond = null,
    // Client-observed elapsed time begins after request preparation and ends at
    // the first validated output fragment, before subscriber callbacks.
    double? ClientTimeToFirstTokenMilliseconds = null,
    // Same-call phase averages; these are distinct from provider-reported rates.
    double? DerivedInputTokensPerSecond = null,
    double? DerivedOutputTokensPerSecond = null,
    // Provider-reported request preparation before queueing (template rendering,
    // tokenization and media preprocessing), where the provider measures it.
    double? InputPreparationMilliseconds = null);

internal static class ProviderTelemetryContract
{
    internal const int MaxSerializedMetricsBytes = 4_096;
    internal const long MaxJsonSafeInteger = 9_007_199_254_740_991;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    internal static HarnessProviderProgress ValidateProgress(HarnessProviderProgress? progress)
    {
        if (progress is null
            || !Enum.IsDefined(progress.Phase)
            || progress.TotalInputTokens < 0
            || progress.CachedInputTokens < 0
            || progress.ProcessedInputTokens < 0
            || progress.TotalInputTokens > MaxJsonSafeInteger
            || progress.CachedInputTokens > MaxJsonSafeInteger
            || progress.ProcessedInputTokens > MaxJsonSafeInteger
            || progress.CachedInputTokens > progress.ProcessedInputTokens
            || progress.ProcessedInputTokens > progress.TotalInputTokens
            || !ValidMetric(progress.ElapsedMilliseconds))
        {
            throw new ProviderProtocolException(
                "Provider returned invalid input-processing progress.");
        }
        return progress;
    }

    internal static HarnessProviderMetrics? ValidateMetrics(HarnessProviderMetrics? metrics)
    {
        if (metrics is null) return null;
        if (metrics.InputTokens is < 0
            || metrics.CachedInputTokens is < 0
            || metrics.OutputTokens is < 0
            || metrics.InputTokens is > MaxJsonSafeInteger
            || metrics.CachedInputTokens is > MaxJsonSafeInteger
            || metrics.OutputTokens is > MaxJsonSafeInteger
            || metrics.CachedInputTokens.HasValue && !metrics.InputTokens.HasValue
            || metrics.CachedInputTokens is long cached
                && metrics.InputTokens is long input && cached > input
            || !ValidOptionalMetric(metrics.TimeToFirstTokenMilliseconds)
            || !ValidOptionalMetric(metrics.QueueTimeMilliseconds)
            || !ValidOptionalMetric(metrics.InputProcessingMilliseconds)
            || !ValidOptionalMetric(metrics.GenerationMilliseconds)
            || !ValidOptionalMetric(metrics.MeanInterTokenLatencyMilliseconds)
            || !ValidOptionalMetric(metrics.InputTokensPerSecond)
            || !ValidOptionalMetric(metrics.OutputTokensPerSecond)
            || !ValidOptionalMetric(metrics.OverallOutputTokensPerSecond)
            || !ValidOptionalMetric(metrics.ClientTimeToFirstTokenMilliseconds)
            || !ValidOptionalMetric(metrics.DerivedInputTokensPerSecond)
            || !ValidOptionalMetric(metrics.DerivedOutputTokensPerSecond)
            || !ValidOptionalMetric(metrics.InputPreparationMilliseconds)
            || metrics.DerivedInputTokensPerSecond is double inputRate
                && (metrics.InputTokens is not long inputTokens
                    || metrics.CachedInputTokens is not long cachedTokens
                    || inputRate != PhaseAverage(inputTokens - cachedTokens, metrics.InputProcessingMilliseconds))
            || metrics.DerivedOutputTokensPerSecond is double outputRate
                && (metrics.OutputTokens is not long outputTokens
                    || outputRate != PhaseAverage(outputTokens, metrics.GenerationMilliseconds))
            || metrics is
            {
                InputTokens: null,
                CachedInputTokens: null,
                OutputTokens: null,
                TimeToFirstTokenMilliseconds: null,
                QueueTimeMilliseconds: null,
                InputProcessingMilliseconds: null,
                GenerationMilliseconds: null,
                MeanInterTokenLatencyMilliseconds: null,
                InputTokensPerSecond: null,
                OutputTokensPerSecond: null,
                OverallOutputTokensPerSecond: null,
                ClientTimeToFirstTokenMilliseconds: null,
                DerivedInputTokensPerSecond: null,
                DerivedOutputTokensPerSecond: null,
                InputPreparationMilliseconds: null
            })
        {
            throw new ProviderProtocolException(
                "Provider returned invalid performance metrics.");
        }
        return metrics;
    }

    internal static string? SerializeMetrics(HarnessProviderMetrics? metrics)
    {
        metrics = ValidateMetrics(metrics);
        if (metrics is null) return null;
        var serialized = JsonSerializer.Serialize(metrics, JsonOptions);
        if (System.Text.Encoding.UTF8.GetByteCount(serialized) > MaxSerializedMetricsBytes)
            throw new InvalidOperationException("Provider metrics exceeded their storage limit.");
        return serialized;
    }

    internal static HarnessProviderMetrics? DeserializeMetrics(string? serialized)
    {
        if (serialized is null) return null;
        if (System.Text.Encoding.UTF8.GetByteCount(serialized) > MaxSerializedMetricsBytes)
            throw new InvalidOperationException("Stored provider metrics exceeded their size limit.");
        try
        {
            return ValidateMetrics(
                JsonSerializer.Deserialize<HarnessProviderMetrics>(serialized, JsonOptions));
        }
        catch (JsonException exception)
        {
            throw new InvalidOperationException("Stored provider metrics were invalid.", exception);
        }
        catch (ProviderProtocolException exception)
        {
            throw new InvalidOperationException("Stored provider metrics were invalid.", exception);
        }
    }

    internal static double? PhaseAverage(long tokens, double? milliseconds)
    {
        if (tokens < 0 || tokens > MaxJsonSafeInteger
            || milliseconds is not > 0 || !double.IsFinite(milliseconds.Value)) return null;
        var rate = tokens * 1000d / milliseconds.Value;
        return double.IsFinite(rate) ? rate : null;
    }

    private static bool ValidOptionalMetric(double? value) =>
        value is null || ValidMetric(value.Value);

    private static bool ValidMetric(double value) =>
        double.IsFinite(value) && value >= 0;
}
