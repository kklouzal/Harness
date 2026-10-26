// Bounded retry of one deferred-loop provider call that failed transiently
// before it produced any output. The caller guarantees that no content,
// reasoning or tool-call start from the failed attempt was published or saved,
// so repeating the identical request cannot duplicate content or tool work.
//
// Retried: connection failures, a timeout before any streamed output, HTTP 5xx
// and HTTP 429. A provider Retry-After is honoured; one beyond the cap ends the
// retries instead of retrying earlier than the provider asked. Everything else
// (other 4xx, protocol and schema failures, context admission refusals, output
// limits, the provider's own stream error events) is not retried.
internal static class ProviderTransientRetry
{
    internal const int MaxRetries = 3;
    // A timeout already spent a whole request-timeout window waiting.
    internal const int MaxTimeoutRetries = 1;
    internal static readonly TimeSpan BaseDelay = TimeSpan.FromSeconds(2);
    internal static readonly TimeSpan MaxBackoff = TimeSpan.FromSeconds(30);
    internal static readonly TimeSpan MaxRetryAfter = TimeSpan.FromSeconds(60);

    internal enum FailureKind { Connection, Timeout, ServerError, RateLimited }

    internal sealed record Failure(FailureKind Kind, int? StatusCode, TimeSpan? RetryAfter);

    internal sealed record Decision(Failure Failure, int Attempt, TimeSpan Delay);

    // providerDeadlineExpired: the per-call inactivity deadline fired while the
    // run itself was not cancelled.
    internal static Failure? Classify(Exception exception, bool providerDeadlineExpired) => exception switch
    {
        ProviderHttpStatusException { StatusCode: 429 } status =>
            new(FailureKind.RateLimited, 429, status.RetryAfter),
        ProviderHttpStatusException { StatusCode: >= 500 and <= 599 } status =>
            new(FailureKind.ServerError, status.StatusCode, status.RetryAfter),
        ProviderHttpStatusException => null,
        OperationCanceledException when providerDeadlineExpired => new(FailureKind.Timeout, null, null),
        ProviderUnavailableException { InnerException: OperationCanceledException or TimeoutException } =>
            new(FailureKind.Timeout, null, null),
        // The transport boundary wraps connect/send failures; the stream parser
        // reports a read disconnect with its (here empty) partial output.
        ProviderUnavailableException { InnerException: HttpRequestException or IOException } =>
            new(FailureKind.Connection, null, null),
        _ => null
    };

    // previousRetries counts earlier retries of this same provider call.
    internal static Decision? Decide(Failure failure, int previousRetries, int previousTimeoutRetries,
        Guid runId, int runSequence)
    {
        if (previousRetries >= MaxRetries) return null;
        if (failure.Kind == FailureKind.Timeout && previousTimeoutRetries >= MaxTimeoutRetries) return null;
        if (failure.RetryAfter > MaxRetryAfter) return null;
        var attempt = previousRetries + 1;
        var backoff = Backoff(runId, runSequence, attempt);
        var delay = failure.RetryAfter is { } retryAfter && retryAfter > backoff ? retryAfter : backoff;
        return new(failure, attempt, delay);
    }

    // Exponential backoff with equal jitter. The jitter is a pure function of the
    // run, its output position and the attempt (like the empty-terminal reseed):
    // concurrent runs spread out, and a retry delay is reproducible from the record.
    internal static TimeSpan Backoff(Guid runId, int runSequence, int attempt)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(attempt);
        var exponential = BaseDelay.Ticks << Math.Min(attempt - 1, 16);
        var ceiling = Math.Min(exponential, MaxBackoff.Ticks);
        Span<byte> key = stackalloc byte[24];
        runId.TryWriteBytes(key);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(key[16..], runSequence);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(key[20..], attempt);
        var sample = System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(
            System.Security.Cryptography.SHA256.HashData(key));
        // Whole milliseconds: timer delays have no finer resolution.
        var half = ceiling / TimeSpan.TicksPerMillisecond / 2;
        return TimeSpan.FromMilliseconds(half + (long)(sample % (ulong)(half + 1)));
    }

    internal static string ExhaustedMessage(string failure, Failure transient, int retries)
    {
        var text = failure.TrimEnd('.');
        return transient.RetryAfter > MaxRetryAfter && retries < MaxRetries
            ? $"{text}; the provider asked to retry after {(long)transient.RetryAfter.Value.TotalSeconds} s, " +
              $"beyond Harness's {(long)MaxRetryAfter.TotalSeconds} s retry limit, so it was not retried."
            : $"{text} (after {retries + 1} attempts).";
    }

    internal static string Describe(Failure failure) => failure.Kind switch
    {
        FailureKind.RateLimited => "HTTP 429",
        FailureKind.ServerError => $"HTTP {failure.StatusCode}",
        FailureKind.Timeout => "timeout before output",
        _ => "connection failure"
    };
}
