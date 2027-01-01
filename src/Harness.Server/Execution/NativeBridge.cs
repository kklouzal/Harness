using System.Buffers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

/// <summary>
/// The typed bridge between the server and one owner's native worker (spec 9.2.2): HTTP/1.1 over the generation's
/// Unix socket, with the server as the only client. A turn is one POST whose response is a bounded NDJSON stream;
/// callbacks ride that stream and their replies are separate POSTs, each independently authenticated.
/// </summary>
internal static class NativeBridgeLimits
{
    internal const string EnvelopeHeader = "X-Harness-Native-Envelope";
    // On a turn: the server reads NativeFrame.Step. A server without it refuses a tool frame that has one, so a worker sends none unasked.
    internal const string StepsHeader = "X-Harness-Native-Steps";
    // On a turn: the server reads HarnessPartialTurn.Kept in a failure and HarnessToolCall.Refusal in a call. A server without it refuses such a frame.
    internal const string KeptHeader = "X-Harness-Native-Kept";
    // On a turn: the server reads tool-argument frames. A server without it refuses a frame type it does not know.
    internal const string ArgumentsHeader = "X-Harness-Native-Arguments";
    internal const int MaxEnvelopeHeaderBytes = 4 * 1024;
    // Terminal frames carry both output bounds twice (aggregate and ordered), JSON-escaped.
    internal const int MaxFrameBytes = HarnessProviderLimits.MaxConversationRequestBytes;
    // Everything but a tool frame's call, which the tool limits bound and which is held until the server replies, and the pieces of
    // a call that is still being written, which are only shown (LiveToolCalls keeps a bounded part). Heartbeats carry nothing.
    internal const long MaxStreamBytes = HarnessProviderLimits.MaxProviderStreamBytes;
    internal const int MaxTurnRequestBytes = HarnessProviderLimits.MaxMediaRequestBytes;
    internal const int MaxReplyBytes = HarnessProviderLimits.MaxMediaRequestBytes;
    internal const int MaxControlBytes = 64 * 1024;
    internal const int MaxCatalogBytes = HarnessProviderLimits.MaxProviderRequestBytes;
    internal const int MaxConcurrentTurns = ClaudeCodeAccountAdmission.ReaderCapacity;
    internal const int MaxOutstandingCallbacks = 64;
    internal const int MaxSettledOperations = 256;
    internal const int MaxFailureMessageChars = ProviderResultContract.MaxDetailLength;
    internal static readonly TimeSpan Heartbeat = TimeSpan.FromSeconds(10);
    // A live worker always beats within this, even while waiting on a tool. Silence means the bridge is lost.
    internal static readonly TimeSpan StreamSilence = TimeSpan.FromSeconds(45);
    // A requested cancel does not prove the native process stopped; this bounds only how long the caller waits to hear.
    internal static readonly TimeSpan CancelSettlement = TimeSpan.FromSeconds(30);
    internal static readonly TimeSpan ControlRequest = TimeSpan.FromSeconds(60);
    // A worker that finished closes its stream at once. Waiting longer would only delay a result already in hand.
    internal static readonly TimeSpan TrailingGrace = TimeSpan.FromSeconds(5);
    internal static readonly TimeSpan SettleProbe = TimeSpan.FromSeconds(5);
}

internal static class NativeKinds
{
    internal static bool IsNative(string? kind) => kind is ProviderTypes.Codex or ProviderTypes.ClaudeCode;
}

/// <summary>
/// What every bridge call is bound to (spec 9.2.2). Derived only by the server from admitted authority and the
/// selected connection; the worker compares the binding half with its handshake and answers nothing on a mismatch.
/// </summary>
internal sealed record NativeEnvelope(
    Guid InstanceId, Guid OwnerUserId, Guid Generation, string PodUid, string NativeContainerId,
    string? NativeKind = null, Guid? ProviderId = null, string? ConfigurationRevision = null,
    Guid? OperationId = null, Guid? RunOrJobId = null, Guid? BrowserSessionId = null, long? AuthGeneration = null)
{
    internal string Encode() => Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(this, NativeBridgeJson.Options));

    internal static NativeEnvelope? TryDecode(string? header)
    {
        if (string.IsNullOrEmpty(header) || header.Length > NativeBridgeLimits.MaxEnvelopeHeaderBytes) return null;
        try { return JsonSerializer.Deserialize<NativeEnvelope>(Convert.FromBase64String(header), NativeBridgeJson.Options); }
        catch (Exception exception) when (exception is FormatException or JsonException) { return null; }
    }
}

/// <summary>The per-operation half of an envelope, which the adapter knows and the client completes.</summary>
internal sealed record NativeCall(
    string Kind, Guid? ProviderId = null, string? ConfigurationRevision = null, Guid? OperationId = null,
    Guid? RunOrJobId = null, Guid? BrowserSessionId = null, long? AuthGeneration = null);

internal static class NativeBridgeJson
{
    internal static readonly JsonSerializerOptions Options = Create();

    private static JsonSerializerOptions Create()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            NumberHandling = JsonNumberHandling.Strict,
            // A worker cannot smuggle a field the contract does not have (an owner, a node, a permission).
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            // Bytes on a private socket, never markup: the default encoder would multiply them.
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            MaxDepth = 64
        };
        options.Converters.Add(new JsonStringEnumConverter(allowIntegerValues: false));
        return options;
    }
}

internal sealed record NativeHandshakeRequest(Guid InstanceId, Guid Owner, Guid Generation, string PodUid, int Protocol, string Role);

/// <summary>The exact identity a native worker proves after authenticating.</summary>
internal sealed record NativeWorkerIdentity(
    Guid InstanceId, Guid Owner, Guid Generation, string PodUid, int Protocol, RuntimeIdentity Runtime,
    string CodexVersion, string ClaudeVersion, string Role)
{
    internal string ContainerId => Runtime.InstanceId.ToString("N");
}

/// <summary>Whether an operation's process is proved finished. A cancel request alone never establishes this.</summary>
internal sealed record NativeSettlement(bool SettlementConfirmed, bool PendingLiveOwner, string? Error = null);

/// <summary>A kind's durable authentication generation. Null generation means unresolved; no process is launched to read it.</summary>
internal sealed record NativeAuthScope(long? Generation, bool Unresolved);

internal sealed record NativeAuthStatusReply(
    bool Authenticated, string? AccountType, string? DisplayIdentifier, string? PlanType, long? AuthGeneration, bool Unresolved);

internal sealed record NativeCatalogReply(IReadOnlyList<ProviderModel> Models, long? AuthGeneration);

internal sealed record NativeLoginStart(string LoginId, string VerificationUrl, string? UserCode, DateTimeOffset ExpiresAt, ProviderAuthenticationFlowKind FlowKind);
internal sealed record NativeLoginPoll(string LoginId, int WaitMilliseconds);
internal sealed record NativeLoginCode(string LoginId, string AuthorizationCode);
internal sealed record NativeLoginTarget(string LoginId);
internal sealed record NativeLoginCompletion(ProviderAuthenticationCompletionState State, DateTimeOffset ExpiresAt);
internal sealed record NativeScopeReply(string Scope);

/// <summary>The configuration a call runs under. It has no base URL, binary, argument, path or environment field to set.</summary>
internal sealed record NativeProviderSnapshot(Guid Id, string Type, string Model, long RequestTimeoutMilliseconds, string ConfigurationJson)
{
    internal static NativeProviderSnapshot From(ProviderConfig provider) => new(provider.Id, provider.Type, provider.Model,
        (long)provider.RequestTimeout.TotalMilliseconds, provider.ConfigurationJson);

    internal ProviderConfig ToProvider(Guid owner) => new(Id, owner, "native", Type, null, Model,
        TimeSpan.FromMilliseconds(RequestTimeoutMilliseconds), Enabled: true, DisplayOrder: 0, ConfigurationJson: ConfigurationJson);

    /// <summary>Provider rows have no revision column; this is the identity of everything that can change a call's meaning.</summary>
    internal string Revision => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(this, NativeBridgeJson.Options))).ToLowerInvariant();
}

internal sealed record NativeSnapshotRequest(NativeProviderSnapshot Provider);
internal sealed record NativeSettleRequest(Guid OperationId, int WaitMilliseconds);

internal sealed record NativeBridgeError(string Code, string Message)
{
    internal const string Binding = "binding";
    internal const string Capacity = "capacity";
    internal const string LoginNotFound = "login_not_found";
    internal const string CodeRejected = "code_rejected";
    internal const string Unsupported = "unsupported";
    internal const string Unavailable = "unavailable";
    internal const string Protocol = "protocol";
    internal const string Conflict = "conflict";
    internal const string Invalid = "invalid";
}

// ---- Turn wire forms. HarnessMessage and HarnessToolResult cannot cross as they are: internal and ignored fields.

internal sealed record NativeWireToolCall(string CallId, string Name, string ArgumentsJson, int? OversizedArgumentBytes = null, string? Refusal = null)
{
    internal static NativeWireToolCall From(HarnessToolCall call) => new(call.CallId, call.Name, call.ArgumentsJson, call.OversizedArgumentBytes, call.Refusal);
    internal HarnessToolCall ToCall() => new(CallId, Name, ArgumentsJson) { OversizedArgumentBytes = OversizedArgumentBytes, Refusal = Refusal };
}

internal sealed record NativeWireMessage(
    HarnessMessageKind Kind, string? Content, string? ToolCallId = null, IReadOnlyList<NativeWireToolCall>? ToolCalls = null,
    string? ReasoningContent = null, Guid? SourceMessageId = null, SkillGuidanceReference? Skill = null, bool OptionalSkill = false,
    DateTimeOffset? GuidanceCreatedAt = null, bool SystemRole = false, bool RuntimeStatusFrame = false, string? ImageDataUrl = null)
{
    internal static NativeWireMessage From(HarnessMessage message) => new(
        message.Kind, message.Content, message.ToolCallId,
        message.ToolCalls.Count == 0 ? null : message.ToolCalls.Select(NativeWireToolCall.From).ToArray(),
        message.ReasoningContent, message.SourceMessageId, message.Skill, message.OptionalSkill, message.GuidanceCreatedAt,
        message.SystemRole, message.RuntimeStatusFrame, message.Image?.DataUrl);

    internal HarnessMessage ToMessage() => HarnessMessage.Rehydrate(
        Kind, Content, ToolCallId, ToolCalls?.Select(call => call.ToCall()).ToArray() ?? [], ReasoningContent, SourceMessageId,
        Skill, OptionalSkill, GuidanceCreatedAt, SystemRole, RuntimeStatusFrame,
        ImageDataUrl is null ? null : new HarnessImageInput(ImageDataUrl));
}

// Name, description and schema only. An MCP binding and strictness selection are server-only and must not cross.
internal sealed record NativeWireTool(string Name, string Description, JsonElement InputSchema);

/// <summary>Which callbacks the server admitted for this turn. A callback it did not admit is refused, not ignored.</summary>
internal sealed record NativeTurnCallbacks(
    bool Tool, bool ToolStarted, bool Content, bool Reasoning, bool Subagent, bool Output, bool Usage, bool Steering, bool Guidance);

// Deliberately no working directory: the worker has no workspace and always uses its managed one (spec 9.2.2).
internal sealed record NativeTurnStart(
    NativeProviderSnapshot Provider,
    IReadOnlyList<NativeWireMessage> Messages,
    string SelectedModel,
    string? ContinuationId,
    string? ContinuationScope,
    IReadOnlyList<NativeWireTool>? Tools,
    string? ReasoningEffort,
    int? ThinkingTokenBudget,
    int? MaxCompletionTokens,
    HarnessToolChoice ToolChoice,
    HarnessPromptCaching PromptCaching,
    bool ContextCheckpointResume,
    HarnessProviderRequestLane RequestLane,
    NativeTurnCallbacks Callbacks,
    int? SamplingSeed = null,
    string? ContinuationForkTurnId = null);

internal static class NativeFrameTypes
{
    internal const string Content = "content";
    internal const string Reasoning = "reasoning";
    internal const string ToolStarted = "tool-started";
    // Target is the call's index in the turn, Call its ID and name in the first piece, Text what follows of its arguments, Flag that it broke off.
    internal const string ToolArguments = "tool-arguments";
    internal const string Subagent = "subagent";
    internal const string Usage = "usage";
    internal const string Output = "output";
    internal const string Tool = "tool";
    internal const string Cancel = "cancel";
    internal const string GuidanceStarted = "guidance-started";
    internal const string GuidancePrepare = "guidance-prepare";
    internal const string GuidanceBeforeSend = "guidance-before-send";
    internal const string GuidanceSettled = "guidance-settled";
    internal const string GuidanceCompacted = "guidance-compacted";
    internal const string Steering = "steering";
    internal const string Heartbeat = "hb";
    internal const string Terminal = "terminal";
}

/// <summary>One NDJSON line, worker to server. Sequence numbers are per operation and contiguous from 1.</summary>
internal sealed record NativeFrame(
    long Seq, string Type, string? Text = null, bool? Flag = null, Guid? Id = null, long? Target = null,
    HarnessSubagentActivity? Subagent = null, HarnessTurnUsage? Usage = null, IReadOnlyList<HarnessOutputItem>? Output = null,
    NativeWireToolCall? Call = null, NativeWireResult? Result = null, NativeFailure? Failure = null, string? Step = null);

internal sealed record NativeWireResult(
    string? ContinuationId, string? NativeTurnId, string? AssistantContent, string? ReasoningContent, HarnessTurnUsage Usage,
    HarnessFinishReason FinishReason, IReadOnlyList<HarnessOutputItem>? OrderedOutput, bool ContextCheckpoint)
{
    internal static NativeWireResult From(HarnessTurnResult result) => new(result.ContinuationId, result.NativeTurnId, result.AssistantContent,
        result.ReasoningContent, result.Usage, result.FinishReason, result.OrderedOutput, result.ContextCheckpoint);

    internal HarnessTurnResult ToResult() => new(ContinuationId, NativeTurnId, AssistantContent, ReasoningContent, [], Usage, FinishReason, OrderedOutput,
        ContextCheckpoint: ContextCheckpoint);
}

internal sealed record NativeWireToolResult(string Content, bool Success, bool ContextCheckpointRequested, string? ImageDataUrl)
{
    internal HarnessToolResult ToResult() => new(Content, Success, ContextCheckpointRequested,
        ImageDataUrl is null ? null : new HarnessImageInput(ImageDataUrl));
}

/// <summary>Server to worker: the answer to one frame that needs one.</summary>
internal sealed record NativeTurnReply(
    long Seq, string? Error = null, NativeWireToolResult? Tool = null, Guid? OfferId = null, string? OfferContent = null, bool? Flag = null)
{
    internal const string ErrorCancelled = "cancelled";
    internal const string ErrorFailed = "failed";
}

internal sealed record NativeSteerRequest(Guid Id, string Content);

/// <summary>Why a turn ended without a result. Kinds preserve the exception categories RunWorker's persistence depends on.</summary>
internal sealed record NativeFailure(string Kind, string Message, HarnessPartialTurn? Partial = null, string? Capability = null,
    long? RetryAfterSeconds = null)
{
    internal const string Cancelled = "cancelled";
    internal const string Callback = "callback";
    internal const string Timeout = "timeout";
    internal const string Unavailable = "unavailable";
    internal const string RateLimited = "rate_limited";
    internal const string AuthRequired = "auth_required";
    internal const string ContinuationMissing = "continuation_missing";
    internal const string Unsupported = "unsupported";
    internal const string Protocol = "protocol";
    internal const string InvalidArgument = "invalid_argument";
    internal const string InvalidOperation = "invalid_operation";
    internal const string Failed = "failed";

    internal static NativeFailure From(Exception exception)
    {
        var partial = (exception as IHarnessProviderStreamFailure)?.PartialTurn;
        var message = Bound(exception.Message);
        for (var cause = exception; cause is not null; cause = cause.InnerException)
            if (cause is NativeCallbackFailedException) return new(Callback, "A tool callback failed.", partial);
        if (NativeRateLimitException.Find(exception) is { } limit)
            return new(RateLimited, Bound(limit.Message), partial, RetryAfterSeconds: (long?)limit.RetryAfter?.TotalSeconds);
        return exception switch
        {
            OperationCanceledException => new(Cancelled, "The native provider operation was cancelled.", partial),
            TimeoutException => new(Timeout, "The native provider did not make progress in time.", partial),
            CodexAuthenticationRequiredException => new(AuthRequired, message, partial),
            CodexContinuationMissingException => new(ContinuationMissing, message),
            UnsupportedProviderCapabilityException unsupported => new(Unsupported, message, partial, unsupported.Capability),
            ProviderUnavailableException => new(Unavailable, message, partial),
            ProviderProtocolException => new(Protocol, message, partial),
            ArgumentException => new(InvalidArgument, message, partial),
            InvalidOperationException => new(InvalidOperation, message, partial),
            _ when partial is not null => new(Failed, message, partial),
            _ => new(Failed, "The native provider operation failed.")
        };
    }

    private static string Bound(string text) =>
        text.Length <= NativeBridgeLimits.MaxFailureMessageChars ? text : text[..NativeBridgeLimits.MaxFailureMessageChars];

    /// <summary>The same category the adapter would have thrown in-process, so a caller's handling does not change across the bridge.</summary>
    internal Exception ToException(string providerType, CancellationToken token, Exception? callbackFailure)
    {
        var partial = Partial is null ? null : ProviderResultContract.ValidatePartialTurn(Partial);
        switch (Kind)
        {
            case Cancelled:
                var cancelled = new OperationCanceledException(Message, token);
                return partial is null ? cancelled
                    : providerType == ProviderTypes.ClaudeCode ? new ClaudeCodeStreamCancellation(Message, partial, cancelled, token)
                    : new CodexAppServerPartialCancellationException(cancelled, partial);
            case Callback:
                var original = callbackFailure ?? new ProviderUnavailableException("A tool callback failed.");
                return partial is null ? original : new CodexAppServerPartialFailureException(original, partial);
            case Timeout:
                return partial is null ? new TimeoutException(Message) : new CodexAppServerPartialTimeoutException(partial);
            case Unavailable:
                return partial is null ? new ProviderUnavailableException(Message) : new ClaudeCodeStreamException(Message, partial);
            case RateLimited:
                return new NativeRateLimitException(Message, RetryAfterSeconds is > 0 and <= int.MaxValue and { } seconds
                    ? TimeSpan.FromSeconds(seconds) : null, partial);
            case AuthRequired:
                return new ProviderUnavailableException(Message);
            case ContinuationMissing:
                return providerType == ProviderTypes.Codex && partial is null && Capability is null && callbackFailure is null
                    ? new CodexContinuationMissingException()
                    : new ProviderProtocolException("The native worker returned an inconsistent continuation recovery receipt.");
            case Unsupported:
                return new UnsupportedProviderCapabilityException(providerType, Capability ?? "Native provider capability");
            case Protocol:
                var protocol = new CodexAppServerProtocolException(Message);
                return partial is null ? protocol : new CodexAppServerPartialProtocolException(protocol, partial);
            case InvalidArgument:
                return new ArgumentException(Message);
            case InvalidOperation:
                return new InvalidOperationException(Message);
            default:
                var failed = new InvalidOperationException(Message);
                return partial is null ? failed : new CodexAppServerPartialFailureException(failed, partial);
        }
    }
}

/// <summary>Worker side: the server answered a callback with a failure. The turn ends; the server keeps the original.</summary>
internal sealed class NativeCallbackFailedException() : Exception("A native tool callback failed on the server.");

/// <summary>
/// The bridge went away with the turn's outcome unknown. This is not a clean provider failure: a dispatched tool may
/// have taken effect, its receipt stays where the server recorded it, and nothing is replayed.
/// </summary>
internal sealed class NativeBridgeLostException(string message, HarnessPartialTurn partial, Exception? inner = null)
    : ProviderUnavailableException(message, inner), IHarnessProviderStreamFailure
{
    public HarnessPartialTurn PartialTurn => partial;
}

/// <summary>The worker answered, and has nothing for this request: the frame it answers was cancelled, or the turn already ended.</summary>
internal sealed class NativeBridgeConflictException(string message) : ProviderUnavailableException(message);

/// <summary>The worker broke the bridge contract. It is treated as lost: the turn stops and nothing the frame asked for runs.</summary>
internal sealed class NativeBridgeViolationException(string message) : ProviderProtocolException(message);

internal static class NativeFrameCodec
{
    private static ReadOnlySpan<byte> Newline => "\n"u8;

    // The writer's own buffer, not a copy of it: each frame is written once and dropped.
    internal static ReadOnlyMemory<byte> Encode(NativeFrame frame)
    {
        var buffer = new ArrayBufferWriter<byte>(256);
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Encoder = NativeBridgeJson.Options.Encoder, SkipValidation = true }))
            JsonSerializer.Serialize(writer, frame, NativeBridgeJson.Options);
        buffer.Write(Newline);
        return buffer.WrittenMemory;
    }

    /// <summary>Reads one line without retaining more than the frame bound. Null is a clean end of stream.</summary>
    internal sealed class Reader(Stream stream)
    {
        private readonly byte[] _buffer = new byte[64 * 1024];
        private int _start;
        private int _end;
        private readonly ArrayBufferWriter<byte> _line = new(4096);

        internal async Task<(NativeFrame Frame, int Bytes)?> ReadAsync(CancellationToken cancellationToken)
        {
            _line.ResetWrittenCount();
            while (true)
            {
                if (_start == _end)
                {
                    _start = 0;
                    _end = await stream.ReadAsync(_buffer, cancellationToken);
                    if (_end == 0)
                    {
                        _start = _end = 0;
                        if (_line.WrittenCount == 0) return null;
                        throw new IOException("The native worker's stream ended inside a frame.");
                    }
                }
                var available = _buffer.AsSpan(_start, _end - _start);
                var newline = available.IndexOf((byte)'\n');
                var take = newline < 0 ? available.Length : newline;
                if (take > NativeBridgeLimits.MaxFrameBytes - _line.WrittenCount)
                    throw new NativeBridgeViolationException("A native worker frame exceeded its size limit.");
                _line.Write(available[..take]);
                _start += newline < 0 ? take : take + 1;
                if (newline < 0) continue;
                try
                {
                    var frame = JsonSerializer.Deserialize<NativeFrame>(_line.WrittenSpan, NativeBridgeJson.Options)
                        ?? throw new JsonException("Empty frame.");
                    return (frame, _line.WrittenCount + 1);
                }
                catch (Exception exception) when (exception is JsonException or NotSupportedException)
                {
                    throw new NativeBridgeViolationException("A native worker frame did not match the bridge contract.");
                }
            }
        }
    }
}
