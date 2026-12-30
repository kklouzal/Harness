// Bounded retry of one deferred-loop provider call that failed transiently
// before it produced any output. The caller guarantees that no content,
// reasoning or tool-call start from the failed attempt was published or saved,
// so repeating the identical request cannot duplicate content or tool work.
//
// Retried: connection failures, a timeout before any streamed output, HTTP 5xx
// and HTTP 429. HTTP 503 with a Retry-After is a rate limit as 429 is: a server
// that is full, not down. A provider Retry-After is honoured; one beyond the cap ends the
// retries instead of retrying earlier than the provider asked. Everything else
// (other 4xx, protocol and schema failures, context admission refusals, output
// limits, the provider's own stream error events) is not retried.
//
// Classify is also the one definition of "provider down" for the outage pause
// (ProviderOutage.cs): the same failures, plus a stream that disconnects after
// output (a Connection failure carrying a partial turn). A timeout after output
// is not an outage: a model that stalls mid-turn would stall again.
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
        ProviderHttpStatusException refused => Refused(refused.StatusCode, refused.RetryAfter),
        // Exact counting, metadata and template requests (OpenAiCompatibleContextService) keep the status they were refused with.
        ProviderContextDiagnosticException { StatusCode: { } status } refused => Refused((int)status, refused.RetryAfter),
        // Non-streaming maintenance completions (OpenAiChatTransport.CompleteNonStreamingAsync).
        ProviderTransientCompletionException refused => Refused(refused.StatusCode, refused.RetryAfter),
        OperationCanceledException when providerDeadlineExpired => new(FailureKind.Timeout, null, null),
        ProviderUnavailableException { InnerException: OperationCanceledException or TimeoutException } =>
            new(FailureKind.Timeout, null, null),
        // The transport boundary wraps connect/send failures; the stream parser
        // reports a read disconnect with its partial output (empty before output).
        ProviderUnavailableException { InnerException: { } inner } when IsUnreachable(inner) =>
            new(FailureKind.Connection, null, null),
        _ => null
    };

    // A 503 that says when to come back is a server at its limit (TensorFold with a full request queue): it serves others.
    private static Failure? Refused(int status, TimeSpan? retryAfter) => status switch
    {
        429 => new(FailureKind.RateLimited, status, retryAfter),
        503 when retryAfter is not null => new(FailureKind.RateLimited, status, retryAfter),
        >= 500 and <= 599 => new(FailureKind.ServerError, status, retryAfter),
        _ => null
    };

    // DNS, connect, reset and a response that ended early. A TLS, protocol or proxy
    // failure, an unusable credential and a refused redirect are configuration
    // faults that waiting does not cure.
    internal static bool IsUnreachable(Exception inner) => inner switch
    {
        _ when ProviderHttp.ConfigurationFault(inner) is not null => false,
        HttpRequestException
        {
            HttpRequestError: HttpRequestError.SecureConnectionError or HttpRequestError.HttpProtocolError
            or HttpRequestError.ProxyTunnelError or HttpRequestError.UserAuthenticationError
            or HttpRequestError.ConfigurationLimitExceeded or HttpRequestError.InvalidResponse
            or HttpRequestError.VersionNegotiationError
        } => false,
        HttpRequestException or IOException => true,
        _ => false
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
        FailureKind.RateLimited => $"HTTP {failure.StatusCode ?? 429}",
        FailureKind.ServerError => $"HTTP {failure.StatusCode}",
        FailureKind.Timeout => "timeout before output",
        _ => "connection failure"
    };
}
