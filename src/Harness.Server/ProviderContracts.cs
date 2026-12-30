using System.Text.Json.Serialization;
using System.Text;

internal enum ProviderReasoningReplayPolicy
{
    Unknown,
    CurrentUserTurn,
    Preserve
}

// MediaLimits are the limits the adapter or model reports next to its modalities (companion
// specification 16.3); unset means the provider publishes none.
// ReasoningEfforts are the selectable efforts the model advertises (null: none known); subagent create accepts these.
internal sealed record HarnessProviderModelSupport(bool Images, bool Videos,
    ProviderReasoningReplayPolicy ReplayPolicy = ProviderReasoningReplayPolicy.Unknown, bool Audio = false,
    ProviderMediaLimits? MediaLimits = null, IReadOnlyList<string>? ReasoningEfforts = null,
    // ProviderThinkingProfile.Date: its prompts start with the day the context began.
    bool DatesPrompt = false)
{
    internal static HarnessProviderModelSupport Validate(HarnessProviderModelSupport? support) =>
        support is not null && Enum.IsDefined(support.ReplayPolicy) ? support
            : throw new ProviderProtocolException("Provider returned invalid model support.");
}

internal interface IProviderTurnExecutor
{
    string ProviderType { get; }
    // True only when the executor can deliver media tool output and account for
    // its context through its native continuation or multimodal admission path.
    bool SupportsImageToolResults => false;
    bool SupportsVideoToolResults => false;
    bool SupportsAudioToolResults => false;
    bool SupportsGuidance => false;
    // True when the provider's wire request carries HarnessTurnRequest.SamplingSeed.
    // Otherwise ValidateCore refuses a seed instead of ignoring it.
    bool SupportsSamplingSeed => false;
    // True when the provider continues a final assistant message (HarnessTurnRequest.ContinueFinalMessage).
    bool SupportsAssistantContinuation => false;

    // Resolve once for the immutable run/model snapshot, before media tool
    // execution. Transport support alone does not establish model modalities.
    Task<HarnessProviderModelSupport> GetModelSupportAsync(
        ProviderConfig provider, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(new HarnessProviderModelSupport(SupportsImageToolResults, SupportsVideoToolResults, Audio: SupportsAudioToolResults));
    }

    Task<HarnessTurnResult> ExecuteTurnAsync(
        ProviderConfig provider,
        HarnessTurnRequest request,
        CancellationToken cancellationToken);
}

internal static class ProviderTurnRequestContract
{
    internal static void ValidateCore(
        ProviderConfig provider,
        HarnessTurnRequest request,
        string providerType,
        bool supportsSamplingSeed = false)
    {
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentNullException.ThrowIfNull(request);
        if (!string.Equals(provider.Type, providerType, StringComparison.Ordinal))
            throw new InvalidOperationException(
                "Provider type did not match the selected executor.");
        if (string.IsNullOrWhiteSpace(request.SelectedModel))
            throw new ArgumentException("Selected model is required.", nameof(request));
        if (!string.Equals(request.SelectedModel, provider.Model, StringComparison.Ordinal))
            throw new InvalidOperationException(
                "Selected model did not match the provider configuration.");
        if (request.Messages is not { Count: > 0 })
            throw new ArgumentException(
                "At least one ordered provider message is required.", nameof(request));
        if (!Enum.IsDefined(request.RequestLane))
            throw new ArgumentOutOfRangeException(nameof(request),
                "Provider request lane is invalid.");
        if (!ProviderResultContract.ValidOptionalText(request.ContinuationScope, 256))
            throw new ArgumentException("Native continuation scope is invalid.", nameof(request));
        if (request.SamplingSeed is { } seed)
        {
            if (!supportsSamplingSeed)
                throw new UnsupportedProviderCapabilityException(providerType, nameof(HarnessTurnRequest.SamplingSeed));
            if (seed < 0) throw new ArgumentException("Sampling seed must be non-negative.", nameof(request));
        }
    }
}

internal enum ProviderHealthState
{
    Reachable,
    Unavailable,
    // Nothing was checked: reading it would have had to start something a passive read may not start.
    Unverified
}

/// <param name="Detail">
/// Why the provider is not reachable, for an Administrator reading Settings: one line of at most
/// <see cref="MaxDetailLength"/> characters built from fixed wording, the provider's kind and an HTTP status, never from
/// request text, a response body or a credential. Null when reachable or when there is no reason to give. It is
/// volatile operator state: never part of a snapshot, fingerprint or anything a model reads.
/// </param>
internal sealed record ProviderHealthStatus(
    [property: JsonIgnore] ProviderHealthState State,
    [property: JsonIgnore] string? Detail = null)
{
    internal const int MaxDetailLength = 500;

    public string Status => State switch
    {
        ProviderHealthState.Reachable => "reachable",
        ProviderHealthState.Unavailable => "unavailable",
        ProviderHealthState.Unverified => "unverified",
        _ => throw new ProviderProtocolException("Provider returned an unknown health state.")
    };
}

internal enum ProviderContextState
{
    Available,
    Unavailable,
    Inconsistent
}

internal sealed record ProviderContextCapability(
    [property: JsonIgnore] ProviderContextState State,
    int? ContextMaximum)
{
    public string Status => State switch
    {
        ProviderContextState.Available => "available",
        ProviderContextState.Unavailable => "unavailable",
        ProviderContextState.Inconsistent => "inconsistent",
        _ => throw new ProviderProtocolException("Provider returned an unknown context state.")
    };
}

internal enum ProviderCompatibilityState
{
    Compatible,
    Incompatible,
    Unavailable
}

internal sealed record ProviderCompatibility(
    [property: JsonIgnore] ProviderCompatibilityState State,
    string? Detail)
{
    public string Status => State switch
    {
        ProviderCompatibilityState.Compatible => "compatible",
        ProviderCompatibilityState.Incompatible => "incompatible",
        ProviderCompatibilityState.Unavailable => "unavailable",
        _ => throw new ProviderProtocolException("Provider returned an unknown compatibility state.")
    };
}

internal sealed record ProviderMetadata(
    ProviderContextCapability Capability,
    ProviderCompatibility Compatibility);

internal static class ProviderResultContract
{
    internal const int MaxPresentationFieldLength = 1_024;
    internal const int MaxDetailLength = 4_096;

    internal static ProviderHealthStatus Validate(ProviderHealthStatus? status)
    {
        if (status is null || !Enum.IsDefined(status.State)
            || status.Detail is { } detail && (detail.Length is 0 or > ProviderHealthStatus.MaxDetailLength
                || detail.AsSpan().IndexOfAny('\r', '\n') >= 0 || !TextBounds.IsPersistable(detail)))
            throw new ProviderProtocolException("Provider returned invalid health metadata.");
        return status;
    }

    internal static ProviderMetadata Validate(ProviderMetadata? metadata)
    {
        if (metadata?.Capability is not { } capability
            || metadata.Compatibility is not { } compatibility
            || !Enum.IsDefined(capability.State)
            || !Enum.IsDefined(compatibility.State)
            || capability.State == ProviderContextState.Available
                != capability.ContextMaximum.HasValue
            || capability.ContextMaximum is <= 0
            || !ValidOptionalText(compatibility.Detail, MaxDetailLength))
            throw new ProviderProtocolException("Provider returned invalid context metadata.");
        return metadata;
    }

    internal static ProviderAuthenticationStatus Validate(
        ProviderAuthenticationStatus? status)
    {
        if (status is null
            || !ValidOptionalText(status.AccountType, MaxPresentationFieldLength)
            || !ValidOptionalText(status.DisplayIdentifier, MaxPresentationFieldLength)
            || !ValidOptionalText(status.PlanType, MaxPresentationFieldLength))
            throw new ProviderProtocolException("Provider returned invalid authentication metadata.");
        return status;
    }

    internal static ProviderAuthenticationChallenge Validate(
        ProviderAuthenticationChallenge? challenge,
        DateTimeOffset now)
    {
        if (challenge is null
            || !ValidText(challenge.LoginId, MaxPresentationFieldLength)
            || !Enum.IsDefined(challenge.FlowKind)
            || (challenge.FlowKind == ProviderAuthenticationFlowKind.DeviceCode
                ? !ValidText(challenge.UserCode, MaxPresentationFieldLength)
                : challenge.UserCode is not null)
            || string.IsNullOrEmpty(challenge.VerificationUrl)
            || challenge.VerificationUrl.Length > MaxDetailLength
            || !Uri.TryCreate(challenge.VerificationUrl, UriKind.Absolute, out var verification)
            || verification.Scheme != Uri.UriSchemeHttps
            || !string.IsNullOrEmpty(verification.UserInfo)
            || challenge.ExpiresAt <= now)
            throw new ProviderProtocolException("Provider returned an invalid authentication challenge.");
        return challenge;
    }

    internal static ProviderAuthenticationCompletion Validate(
        ProviderAuthenticationCompletion? completion)
    {
        if (completion is null
            || !Enum.IsDefined(completion.State)
            || completion.ExpiresAt == default)
            throw new ProviderProtocolException("Provider returned invalid authentication completion metadata.");
        return completion;
    }

    internal static int ValidatePromptTokenCount(int count)
    {
        if (count < 0)
            throw new ProviderProtocolException("Provider returned an invalid prompt-token count.");
        return count;
    }

    internal static string ValidateContinuationScope(string? scope)
    {
        if (!ValidText(scope, 256))
            throw new ProviderProtocolException(
                "Provider returned an invalid native-continuation scope.");
        return scope!;
    }

    internal static int ValidateEmbeddingDimensions(int dimensions)
    {
        if (dimensions is < 1 or > HarnessProviderLimits.MaxEmbeddingDimensions)
            throw new ProviderProtocolException(
                "Provider returned invalid embedding dimensions.");
        return dimensions;
    }

    internal static float[] ValidateEmbedding(
        float[]? embedding,
        int expectedDimensions)
    {
        ValidateEmbeddingDimensions(expectedDimensions);
        if (embedding is null || embedding.Length != expectedDimensions)
            throw new ProviderProtocolException(
                "Provider returned an invalid embedding vector.");
        // Semantic consumers use pgvector cosine, whose squared norms accumulate
        // in float32. Finite components alone permit zero, underflowed and
        // overflowing norms, which cannot represent a usable cosine direction.
        // This is a usability guard, not normalization or a score-quality claim.
        var squaredNorm = 0f;
        foreach (var component in embedding)
        {
            if (!float.IsFinite(component))
                throw new ProviderProtocolException("Provider returned an invalid embedding vector.");
            squaredNorm += component * component;
        }
        if (!(squaredNorm > 0) || !float.IsFinite(squaredNorm))
            throw new ProviderProtocolException("Provider returned an embedding vector without a usable float32 cosine norm.");
        return embedding;
    }

    internal static HarnessTextCompletion ValidateTextCompletion(
        HarnessTextCompletion? completion,
        int maximumContentBytes)
    {
        if (maximumContentBytes is <= 0 or > HarnessProviderLimits.MaxProviderResponseBytes)
            throw new ArgumentOutOfRangeException(nameof(maximumContentBytes));
        if (completion is null
            || completion.Content is null || !TextBounds.IsPersistable(completion.Content)
            || !Enum.IsDefined(completion.FinishReason)
            || Encoding.UTF8.GetByteCount(completion.Content) > maximumContentBytes
            || completion.Usage is { } usage
                && (usage.PromptTokens < 0
                    || usage.CompletionTokens < 0
                    || usage.TotalTokens < 0
                    || (long)usage.PromptTokens + usage.CompletionTokens
                        != usage.TotalTokens))
            throw new ProviderProtocolException(
                "Provider returned an invalid text-completion envelope.");
        if (completion.FunctionCall is { } call)
        {
            // Private submissions use their caller's response bound, not the
            // foreground tool-argument cap (large structured submissions can exceed it).
            if (!ValidText(call.CallId, HarnessProviderLimits.MaxToolCallIdLength)
                || !ValidText(call.Name, HarnessProviderLimits.MaxToolNameLength)
                || !string.Equals(completion.Content, call.ArgumentsJson, StringComparison.Ordinal))
                throw new ProviderProtocolException("Provider private-function arguments disagree with its text completion.");
        }
        return completion;
    }

    internal static HarnessToolCall ValidateToolCall(HarnessToolCall? call)
    {
        if (call is null
            || !ValidText(call.CallId, HarnessProviderLimits.MaxToolCallIdLength)
            || !ValidText(call.Name, HarnessProviderLimits.MaxToolNameLength)
            || call.ArgumentsJson is null || !TextBounds.IsPersistable(call.ArgumentsJson)
            || Encoding.UTF8.GetByteCount(call.ArgumentsJson)
                > HarnessProviderLimits.MaxToolArgumentsBytes)
            throw new ProviderProtocolException(
                "Provider returned an invalid tool call.");
        return call;
    }

    internal static HarnessToolCallStart ValidateToolCallStart(HarnessToolCallStart? call)
    {
        if (call is null
            || !ValidText(call.CallId, HarnessProviderLimits.MaxToolCallIdLength)
            || !ValidText(call.Name, HarnessProviderLimits.MaxToolNameLength))
            throw new ProviderProtocolException(
                "Provider returned an invalid tool-call start notification.");
        return call;
    }

    internal static IReadOnlyList<HarnessOutputItem> ValidateOrderedOutput(
        IReadOnlyList<HarnessOutputItem>? output)
    {
        if (output is null)
            throw new ProviderProtocolException(
                "Provider returned invalid ordered output.");
        var assistantBytes = 0;
        var reasoningBytes = 0;
        foreach (var item in output)
        {
            if (item?.Content is null || !TextBounds.IsPersistable(item.Content))
                throw new ProviderProtocolException(
                    "Provider returned invalid ordered output.");
            var bytes = Encoding.UTF8.GetByteCount(item.Content);
            if (item.Reasoning)
            {
                if (bytes > HarnessProviderLimits.MaxReasoningContentBytes - reasoningBytes)
                    throw new ProviderProtocolException(
                        "Provider reasoning output exceeded its size limit.");
                reasoningBytes += bytes;
            }
            else
            {
                if (bytes > HarnessProviderLimits.MaxAssistantContentBytes - assistantBytes)
                    throw new ProviderProtocolException(
                        "Provider assistant output exceeded its size limit.");
                assistantBytes += bytes;
            }
        }
        return output;
    }

    internal static HarnessPartialTurn ValidatePartialTurn(HarnessPartialTurn? partialTurn)
    {
        if (partialTurn is null
            || partialTurn.Content is { } content
                && (!TextBounds.IsPersistable(content) || Encoding.UTF8.GetByteCount(content)
                    > HarnessProviderLimits.MaxAssistantContentBytes)
            || partialTurn.ReasoningContent is { } reasoning
                && (!TextBounds.IsPersistable(reasoning) || Encoding.UTF8.GetByteCount(reasoning)
                    > HarnessProviderLimits.MaxReasoningContentBytes)
            || partialTurn.Kept is { } kept
                && (!ValidText(kept.ContinuationId, HarnessProviderLimits.MaxNativeIdLength) || kept.AnsweredCalls < 0
                    || kept.NativeTurnId is { } turn && !ValidText(turn, HarnessProviderLimits.MaxNativeIdLength)))
            throw new ProviderProtocolException(
                "Provider returned invalid partial output.");
        return partialTurn;
    }

    internal static void AccumulateStreamingDelta(
        ref int accumulatedBytes,
        string? delta,
        int maximumBytes,
        string outputKind)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumBytes);
        if (delta is null || !TextBounds.IsPersistable(delta) || !ValidText(outputKind, 100))
            throw new ProviderProtocolException(
                "Provider returned an invalid streaming delta.");
        var deltaBytes = Encoding.UTF8.GetByteCount(delta);
        while (true)
        {
            var current = Volatile.Read(ref accumulatedBytes);
            if (deltaBytes > maximumBytes - current)
                throw new ProviderProtocolException(
                    $"Provider streaming {outputKind} exceeded its size limit.");
            if (Interlocked.CompareExchange(
                    ref accumulatedBytes, current + deltaBytes, current) == current)
                return;
        }
    }

    internal static bool ValidOptionalText(string? value, int maximum) =>
        value is null || ValidText(value, maximum);

    internal static bool ValidText(string? value, int maximum) =>
        !string.IsNullOrWhiteSpace(value) && TextBounds.IsPersistable(value) && value.Length <= maximum
        && value == value.Trim();
}

internal class ProviderProtocolException : InvalidOperationException
{
    internal ProviderProtocolException(
        string message,
        Exception? inner = null) : base(message, inner) { }
}

internal class ProviderUnavailableException(string message, Exception? inner = null)
    : Exception(message, inner);

// A provider refused a request with an HTTP status before any response body was
// read. RetryAfter is the provider's own Retry-After hint, when it sent one.
internal sealed class ProviderHttpStatusException(string message, int statusCode, TimeSpan? retryAfter)
    : ProviderUnavailableException(message)
{
    internal int StatusCode { get; } = statusCode;
    internal TimeSpan? RetryAfter { get; } = retryAfter;
}

/// <summary>
/// A native provider (Codex, Claude Code) ended its turn because the account reached a usage or rate limit, or the service had
/// no capacity. RetryAfter is when it takes requests again, where it said so. The turn is not repeated: it may have run tools.
/// </summary>
internal sealed class NativeRateLimitException(string message, TimeSpan? retryAfter, HarnessPartialTurn? partial = null)
    : ProviderUnavailableException(message), IHarnessProviderStreamFailure
{
    internal TimeSpan? RetryAfter { get; } = retryAfter;
    public HarnessPartialTurn PartialTurn { get; } = partial ?? new(null, null);

    internal static NativeRateLimitException? Find(Exception exception)
    {
        for (var cause = exception; cause is not null; cause = cause.InnerException)
            if (cause is NativeRateLimitException limit) return limit;
        return null;
    }
}

internal class ProviderContextUnavailableException : ProviderUnavailableException
{
    internal ProviderContextUnavailableException(string message) : base(message) { }
    internal ProviderContextUnavailableException(string message, Exception? innerException)
        : base(message, innerException) { }
}

// Exact measurement exceeded a bounded transport budget. A smaller prompt may be
// measurable; this is not evidence that the provider itself is unavailable.
internal sealed class ProviderPromptMeasurementTooLargeException(string message, Exception? inner = null)
    : ProviderContextUnavailableException(message, inner);
