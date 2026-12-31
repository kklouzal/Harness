using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

// ProviderId selects the provider's credential (ProviderHttp); Guid.Empty sends none.
internal sealed record OpenAiCompatibleEndpoint(
    Uri BaseUrl,
    string Model,
    TimeSpan RequestTimeout,
    Guid ProviderId)
{
    internal static OpenAiCompatibleEndpoint For(ProviderConfig provider) =>
        new(provider.RequireBaseUrl(), provider.Model, provider.RequestTimeout, provider.Id);
}

internal sealed class OpenAiCompatibleContextService
{
    private readonly IHttpClientFactory httpClientFactory;
    private readonly ThinkingControlDiscovery thinkingDiscovery;

    public OpenAiCompatibleContextService(IHttpClientFactory httpClientFactory, ThinkingControlDiscovery? thinkingDiscovery = null)
    {
        this.httpClientFactory = httpClientFactory;
        this.thinkingDiscovery = thinkingDiscovery ?? new(httpClientFactory);
    }

    internal Task<ProviderThinkingProfile> ResolveThinkingProfileAsync(ProviderConfig provider, CancellationToken cancellationToken) =>
        thinkingDiscovery.ResolveProfileAsync(provider, cancellationToken);

    /// <summary>The same for a run, which waits longer for a provider that has not answered yet.</summary>
    internal Task<ProviderThinkingProfile> ResolveRunThinkingProfileAsync(ProviderConfig provider, CancellationToken cancellationToken) =>
        thinkingDiscovery.ResolveProfileAsync(provider, cancellationToken, forRun: true);

    internal const string HttpClientName = "openai-compatible.context";
    internal const string NotUsedForConversations = "Not checked; this provider is not used for conversations.";
    internal const string LlamaChatCountEndpoint = "v1/chat/completions/input_tokens";
    internal const int MaxMetadataResponseBytes = 262_144;
    internal const int MaxTemplateResponseBytes = HarnessProviderLimits.MaxProviderResponseBytes;
    // Whole-context measurement precedes chunk selection. Token-ID arrays can be
    // substantially larger than the bounded transcript (about 4.5 response bytes
    // per Qwen token were measured), so this admits any conversation transcript
    // within its text bound down to about 1.1 bytes per token. Summary admission
    // retains the smaller budget so it can select smaller chunks instead.
    internal const int MaxContextMeasurementResponseBytes = 4 * HarnessProviderLimits.MaxConversationContextContentBytes;
    // Optional capability probes (runtime-system placement, props) are bounded
    // well below a generation timeout; TensorFold's probe uses the same bound.
    internal static readonly TimeSpan CapabilityTimeout = TimeSpan.FromSeconds(2);
    private const string RuntimeProbeBaseInstruction =
        "Harness runtime-system-message capability probe base instruction.";
    private const string RuntimeProbeLateInstruction =
        "[Harness runtime-system-message capability probe: late instruction]";

    private const string RuntimeProbeToolInstruction =
        "[Harness runtime-system-message capability probe: completed-tool instruction]";

    internal async Task<bool> ProbeRuntimeSystemMessageAsync(
        ProviderConfig provider,
        bool isVllm,
        string providerLabel,
        CancellationToken cancellationToken,
        IReadOnlyList<HarnessToolDefinition>? tools = null)
    {
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentException.ThrowIfNullOrWhiteSpace(providerLabel);
        IReadOnlyList<HarnessMessage> messages =
        [
            HarnessMessage.Instruction(RuntimeProbeBaseInstruction),
            HarnessMessage.User("Earlier user message."),
            HarnessMessage.Assistant("Earlier assistant message."),
            HarnessMessage.RuntimeInstruction(RuntimeProbeLateInstruction),
            HarnessMessage.User("Current user message."),
            HarnessMessage.Assistant(null, [new HarnessToolCall("harness_probe", ContextTools.StatusName, "{}")]),
            HarnessMessage.ToolResult("harness_probe", "The probe tool group is complete."),
            HarnessMessage.Guidance(RuntimeProbeToolInstruction, systemRole: true)
        ];
        var requestBytes = isVllm
            ? OpenAiCompatibleRequestBuilder.SerializeVllmTokenizeRequest(
                provider.Model, messages, "auto", tools)
            : OpenAiCompatibleRequestBuilder.SerializeApplyTemplateRequest(messages, tools: tools);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(MinimumTimeout(CapabilityTimeout, provider.RequestTimeout));
        try
        {
            using var document = await SendRuntimeSystemProbeAsync(
                provider,
                isVllm ? "tokenize" : "apply-template",
                requestBytes,
                providerLabel,
                timeout.Token);
            if (document is null) return false;
            if (isVllm)
            {
                var tokens = ParseVllmProbeTokens(document.RootElement);
                var detokenizeBytes = OpenAiCompatibleRequestBuilder.SerializeVllmDetokenizeRequest(
                    provider.Model, tokens);
                using var detokenized = await SendRuntimeSystemProbeAsync(
                    provider, "detokenize", detokenizeBytes, providerLabel, timeout.Token);
                if (detokenized is null) return false;
                if (!detokenized.RootElement.TryGetProperty("prompt", out var detokenizedPrompt)
                    || detokenizedPrompt.ValueKind != JsonValueKind.String)
                {
                    throw new ProviderContextDiagnosticException(
                        "vLLM returned invalid runtime-system-message capability data.");
                }
                return ContainsOrderedProbeInstructions(ReadText(detokenizedPrompt));
            }

            if (!document.RootElement.TryGetProperty("prompt", out var prompt)
                || prompt.ValueKind != JsonValueKind.String)
            {
                throw new ProviderContextDiagnosticException(
                    "llama.cpp returned invalid runtime-system-message capability data.");
            }
            return ContainsOrderedProbeInstructions(ReadText(prompt));
        }
        catch (ProviderContextUnavailableException)
        {
            throw;
        }
        catch (Exception exception) when (
            exception is HttpRequestException or IOException or JsonException or ResponseTooLargeException
            || exception is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            throw new ProviderContextDiagnosticException(
                $"{providerLabel} runtime-system-message capability was unavailable.", exception);
        }
    }

    private async Task<JsonDocument?> SendRuntimeSystemProbeAsync(
        ProviderConfig provider,
        string endpoint,
        byte[] requestBytes,
        string providerLabel,
        CancellationToken cancellationToken)
    {
        using var request = OpenAiCompatibleRequestBuilder.JsonPost(
            provider, endpoint, requestBytes);
        using var client = httpClientFactory.CreateClient(HttpClientName);
        using var response = await client.SendAsync(
            request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            if (IsDefinitiveTemplateRejection(response.StatusCode)) return null;
            throw new ProviderContextDiagnosticException(
                $"{providerLabel} runtime-system-message capability was unavailable.");
        }
        if (!string.Equals(
                response.Content.Headers.ContentType?.MediaType,
                "application/json",
                StringComparison.OrdinalIgnoreCase))
        {
            throw new ProviderContextDiagnosticException(
                $"{providerLabel} returned invalid runtime-system-message capability data.");
        }
        if (response.Content.Headers.ContentLength is long length
            && length > MaxTemplateResponseBytes)
        {
            throw new ProviderContextDiagnosticException(
                $"{providerLabel} runtime-system-message capability response exceeded its limit.");
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        await using var bounded = new BoundedReadStream(
            stream, MaxTemplateResponseBytes, static () => new ResponseTooLargeException());
        var document = await JsonDocument.ParseAsync(bounded, new JsonDocumentOptions
        {
            AllowTrailingCommas = false,
            AllowDuplicateProperties = false,
            CommentHandling = JsonCommentHandling.Disallow,
            MaxDepth = 32
        }, cancellationToken);
        if (document.RootElement.ValueKind != JsonValueKind.Object)
        {
            document.Dispose();
            throw new ProviderContextDiagnosticException(
                $"{providerLabel} returned invalid runtime-system-message capability data.");
        }
        return document;
    }

    private static IReadOnlyList<long> ParseVllmProbeTokens(JsonElement root)
    {
        if (!root.TryGetProperty("count", out var count)
            || count.ValueKind != JsonValueKind.Number
            || !count.TryGetInt32(out var tokenCount)
            || tokenCount < 0
            || !root.TryGetProperty("tokens", out var tokensElement)
            || tokensElement.ValueKind != JsonValueKind.Array)
        {
            throw new ProviderContextDiagnosticException(
                "vLLM returned invalid runtime-system-message capability data.");
        }

        // Do not preallocate from the untrusted declared count. The bounded response limits
        // actual elements, and equality is validated after enumeration.
        var tokens = new List<long>();
        foreach (var token in tokensElement.EnumerateArray())
        {
            if (token.ValueKind != JsonValueKind.Number
                || !token.TryGetInt64(out var tokenId)
                || tokenId < 0)
            {
                throw new ProviderContextDiagnosticException(
                    "vLLM returned invalid runtime-system-message capability data.");
            }
            tokens.Add(tokenId);
        }
        if (tokens.Count != tokenCount)
        {
            throw new ProviderContextDiagnosticException(
                "vLLM returned invalid runtime-system-message capability data.");
        }
        return tokens;
    }

    private static bool ContainsOrderedProbeInstructions(string rendered)
    {
        var baseIndex = rendered.IndexOf(
            RuntimeProbeBaseInstruction, StringComparison.Ordinal);
        var lateIndex = rendered.IndexOf(
            RuntimeProbeLateInstruction, StringComparison.Ordinal);
        var toolIndex = rendered.IndexOf(RuntimeProbeToolInstruction, StringComparison.Ordinal);
        return baseIndex >= 0 && lateIndex > baseIndex && toolIndex > lateIndex;
    }

    internal static bool IsDefinitiveTemplateRejection(HttpStatusCode statusCode) => statusCode is
        HttpStatusCode.BadRequest or
        HttpStatusCode.NotFound or
        HttpStatusCode.MethodNotAllowed or
        HttpStatusCode.UnsupportedMediaType or
        HttpStatusCode.UnprocessableEntity;

    internal async Task<ProviderMetadata> GetMetadataAsync(
        ProviderConfig provider,
        CancellationToken cancellationToken)
    {
        var metadata = (await GetLlamaMetadataAsync(OpenAiCompatibleEndpoint.For(provider), cancellationToken)).Metadata;
        // As for vLLM: a provider for embeddings or reranking needs no chat template, so the one it has is not judged.
        return ProviderUsage.ServesConversations(provider.UseFor)
            ? metadata
            : metadata with { Compatibility = new(ProviderCompatibilityState.Unavailable, NotUsedForConversations) };
    }

    internal async Task<ProviderMetadata> GetLlamaOrchestrationMetadataAsync(
        ProviderConfig provider,
        CancellationToken cancellationToken)
    {
        var resolved = await GetLlamaMetadataAsync(OpenAiCompatibleEndpoint.For(provider),
            cancellationToken, required: true);
        return resolved.CompletionCapable
            ? resolved.Metadata
            : resolved.Metadata with
            {
                Compatibility = new ProviderCompatibility(
                    ProviderCompatibilityState.Incompatible,
                    "The configured llama.cpp model does not advertise completion capability.")
            };
    }

    internal async Task<int> GetLlamaTotalSlotsAsync(
        ProviderConfig provider,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(provider);
        var endpoint = OpenAiCompatibleEndpoint.For(provider);
        var props = await TryGetPropsMetadataAsync(endpoint, cancellationToken, required: true);
        return props?.TotalSlots is > 0
            ? props.TotalSlots.Value
            : throw new ProviderContextDiagnosticException(
                "llama.cpp props metadata has no valid total slot count.");
    }

    internal async Task<IReadOnlyList<HttpProviderModel>> ListModelsAsync(
        ProviderConfig provider,
        CancellationToken cancellationToken,
        string providerLabel = "Provider")
    {
        var settings = OpenAiCompatibleEndpoint.For(provider);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(provider.RequestTimeout);
        using var document = await GetJsonAsync(
            settings,
            "v1/models",
            MaxMetadataResponseBytes,
            timeout.Token,
            providerLabel);
        var root = document.RootElement;
        if (!root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
            throw new ProviderContextDiagnosticException("Provider returned invalid model catalog data.");

        var result = new List<HttpProviderModel>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in data.EnumerateArray())
        {
            if (result.Count >= 1_000
                || item.ValueKind != JsonValueKind.Object
                || !item.TryGetProperty("id", out var idElement)
                || idElement.ValueKind != JsonValueKind.String)
                throw new ProviderContextDiagnosticException("Provider returned invalid or oversized model catalog data.");
            var identity = ReadText(idElement);
            if (!ProviderResultContract.ValidText(identity, ProviderConfig.MaxModelLength) || !ids.Add(identity))
                throw new ProviderContextDiagnosticException("Provider returned invalid or oversized model catalog data.");
            result.Add(new(identity,
                TryGetRuntimeContext(item, out var context) ? context : null));
        }
        return result;
    }

    private async Task<LlamaMetadata> GetLlamaMetadataAsync(
        OpenAiCompatibleEndpoint provider,
        CancellationToken cancellationToken,
        bool required = false)
    {
        var propsTask = TryGetPropsMetadataAsync(provider, cancellationToken, required);
        var modelsTask = TryGetModelMetadataAsync(provider, cancellationToken, required: required);
        await Task.WhenAll(propsTask, modelsTask);
        var props = await propsTask;
        var model = await modelsTask;
        var capability = props?.ContextMaximum is int propsContext
            && model?.ContextMaximum is int modelContext
            && propsContext != modelContext
                ? new ProviderContextCapability(ProviderContextState.Inconsistent, null)
                : (props?.ContextMaximum ?? model?.ContextMaximum) is int maximum
                    ? new ProviderContextCapability(ProviderContextState.Available, maximum)
                    : new ProviderContextCapability(ProviderContextState.Unavailable, null);
        return new(
            new ProviderMetadata(capability, props?.Compatibility
                ?? new ProviderCompatibility(ProviderCompatibilityState.Unavailable,
                    "llama.cpp compatibility metadata was unavailable.")),
            model?.CompletionCapable == true);
    }

    internal async Task<ProviderMetadata> GetVllmMetadataAsync(
        ProviderConfig provider,
        CancellationToken cancellationToken)
    {
        var settings = OpenAiCompatibleEndpoint.For(provider);
        var context = (await TryGetModelMetadataAsync(
            settings, cancellationToken, "vLLM"))?.ContextMaximum;
        if (context is null)
        {
            return new(
                new ProviderContextCapability(ProviderContextState.Unavailable, null),
                new ProviderCompatibility(ProviderCompatibilityState.Unavailable,
                    "vLLM model metadata was unavailable."));
        }
        // A provider for embeddings only takes no chat prompts: its context size stands, and no chat template is probed.
        if (!ProviderUsage.ServesConversations(provider.UseFor))
            return new(new ProviderContextCapability(ProviderContextState.Available, context),
                new ProviderCompatibility(ProviderCompatibilityState.Unavailable, NotUsedForConversations));

        try
        {
            using var probeTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            probeTimeout.CancelAfter(MinimumTimeout(CapabilityTimeout, provider.RequestTimeout));
            await CountVllmPromptTokensAsync(
                provider,
                () => OpenAiCompatibleRequestBuilder.SerializeVllmTokenizeRequest(
                    provider.Model, [HarnessMessage.User("Harness compatibility probe.")], "auto"),
                probeTimeout.Token);
            return new(
                new ProviderContextCapability(ProviderContextState.Available, context),
                new ProviderCompatibility(ProviderCompatibilityState.Compatible, null));
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new(
                new ProviderContextCapability(ProviderContextState.Available, context),
                new ProviderCompatibility(ProviderCompatibilityState.Unavailable,
                    "vLLM compatibility probe timed out."));
        }
        catch (ProviderContextUnavailableException exception)
        {
            var incompatibilityProven = exception is ProviderContextDiagnosticException diagnostic
                && diagnostic.StatusCode is HttpStatusCode status && IsDefinitiveTemplateRejection(status);
            return new(
                new ProviderContextCapability(ProviderContextState.Available, context),
                new ProviderCompatibility(
                    incompatibilityProven ? ProviderCompatibilityState.Incompatible
                        : ProviderCompatibilityState.Unavailable, exception.Message));
        }
    }

    internal async Task<ProviderMetadata> GetVllmOrchestrationMetadataAsync(
        ProviderConfig provider,
        CancellationToken cancellationToken)
    {
        var settings = OpenAiCompatibleEndpoint.For(provider);
        var context = (await TryGetModelMetadataAsync(
            settings, cancellationToken, "vLLM", required: true))?.ContextMaximum;
        if (context is null)
        {
            return new(
                new ProviderContextCapability(ProviderContextState.Unavailable, null),
                new ProviderCompatibility(ProviderCompatibilityState.Unavailable,
                    "vLLM model metadata was unavailable."));
        }

        // Orchestration exact-counts the real request immediately after metadata admission.
        // Avoid a redundant synthetic tokenize request here; that real count remains the
        // authoritative chat-template compatibility check.
        return new(
            new ProviderContextCapability(ProviderContextState.Available, context),
            new ProviderCompatibility(ProviderCompatibilityState.Compatible, null));
    }

    internal async Task<int> CountVllmPromptTokensAsync(
        ProviderConfig provider,
        IReadOnlyList<HarnessMessage> messages,
        string toolChoice,
        CancellationToken cancellationToken,
        IReadOnlyList<HarnessToolDefinition>? tools = null,
        string? reasoningEffort = null)
    {
        var profile = await thinkingDiscovery.ResolveProfileAsync(provider, cancellationToken);
        var control = reasoningEffort is null ? ThinkingControl.Unknown : profile.Select(reasoningEffort);
        return await CountVllmPromptTokensAsync(
            provider,
            () => OpenAiCompatibleRequestBuilder.SerializeVllmTokenizeRequest(
                provider.Model, messages, toolChoice, tools, control, profile,
                MediaLimits.Resolve(provider.ConfigurationJson, null).EncodedBudget),
            cancellationToken, MaxContextMeasurementResponseBytes,
            images: messages.Any(message => message.HasMediaInput));
    }

    internal async Task<int> CountPlainVllmPromptTokensAsync(
        ProviderConfig provider,
        IReadOnlyList<HarnessMessage> messages,
        CancellationToken cancellationToken,
        bool? enableThinking = null,
        HarnessFunctionDefinition? function = null,
        HarnessJsonSchema? jsonSchema = null)
    {
        var profile = await thinkingDiscovery.ResolveProfileAsync(provider, cancellationToken);
        var selectedControl = profile.Toggle.ForRequest(enableThinking);
        OpenAiCompatibleRequestBuilder.RequireVllmOutputControlCounting(profile, jsonSchema is not null || function is not null);
        OpenAiCompatibleRequestBuilder.ValidateModelCapabilities(profile, messages, function is not null,
            jsonSchema is not null, enableThinking is null ? ThinkingControl.Unknown
                : selectedControl with { OnValue = enableThinking.Value ? selectedControl.OnValue : selectedControl.OffValue });
        return await CountVllmPromptTokensAsync(
            provider,
            () => SerializePlainVllmTokenizeRequest(provider.Model, messages, enableThinking, function, selectedControl, profile),
            cancellationToken);
    }

    private async Task<int> CountVllmPromptTokensAsync(
        ProviderConfig provider,
        Func<byte[]> serializeRequest,
        CancellationToken cancellationToken,
        int maxResponseBytes = MaxTemplateResponseBytes,
        bool images = false)
    {
        var providerSettings = OpenAiCompatibleEndpoint.For(provider);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(provider.RequestTimeout);
            if (images)
            {
                // Older /tokenize implementations returned text placeholders rather
                // than expanded multimodal tokens. Keep their text-only support intact.
                using var version = await SendJsonAsync(providerSettings, HttpMethod.Get, "version", null,
                    4096, timeout.Token, "vLLM");
                if (!version.RootElement.TryGetProperty("version", out var value)
                    || value.ValueKind != JsonValueKind.String
                    || !SupportsVllmMultimodalCounting(ReadText(value)))
                    throw new ProviderContextDiagnosticException(
                        "Media tools require vLLM 0.27.1 or newer with multimodal /tokenize support; no generation request was sent.");
            }
            var requestBytes = serializeRequest();
            using var document = await SendJsonAsync(
                providerSettings,
                HttpMethod.Post,
                "tokenize",
                requestBytes,
                maxResponseBytes,
                timeout.Token,
                "vLLM",
                promptMeasurement: true, visualInput: images);
            if (!document.RootElement.TryGetProperty("count", out var count)
                || count.ValueKind != JsonValueKind.Number
                || !count.TryGetInt32(out var tokenCount)
                || tokenCount < 0)
            {
                throw new ProviderContextDiagnosticException("vLLM tokenize response has no valid non-negative integer count.");
            }
            return tokenCount;
        }
        catch (ProviderContextUnavailableException)
        {
            throw;
        }
        catch (Exception exception) when (
            exception is HttpRequestException or IOException or TimeoutException or JsonException or OverflowException
            || (exception is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            throw Wrapped("vLLM", "exact prompt counting", exception);
        }
    }

    internal static bool SupportsVllmMultimodalCounting(string? version) =>
        version is { Length: > 0 and <= 100 }
        && Version.TryParse(version.Split('+', '-')[0], out var parsed)
        && parsed >= new Version(0, 27, 1);

    internal async Task<int> CountPromptTokensAsync(
        ProviderConfig provider,
        IReadOnlyList<HarnessMessage> messages,
        CancellationToken cancellationToken) => await CountPromptTokensAsync(
            OpenAiCompatibleEndpoint.For(provider), messages, "auto", cancellationToken,
            thinkingProfile: await thinkingDiscovery.ResolveProfileAsync(provider, cancellationToken),
            mediaBudget: MediaLimits.Resolve(provider.ConfigurationJson, null).EncodedBudget);

    internal async Task<int> CountPromptTokensAsync(
        ProviderConfig provider,
        IReadOnlyList<HarnessMessage> messages,
        string toolChoice,
        CancellationToken cancellationToken,
        IReadOnlyList<HarnessToolDefinition>? tools = null,
        string? reasoningEffort = null)
    {
        var profile = await thinkingDiscovery.ResolveProfileAsync(provider, cancellationToken);
        return await CountPromptTokensAsync(
            OpenAiCompatibleEndpoint.For(provider),
            messages, toolChoice, cancellationToken, tools,
            reasoningEffort is null ? ThinkingControl.Unknown : profile.Select(reasoningEffort), profile,
            MediaLimits.Resolve(provider.ConfigurationJson, null).EncodedBudget);
    }

    internal async Task<int> CountPlainPromptTokensAsync(
        ProviderConfig provider,
        IReadOnlyList<HarnessMessage> messages,
        CancellationToken cancellationToken,
        bool? enableThinking = null,
        HarnessFunctionDefinition? function = null,
        HarnessJsonSchema? jsonSchema = null)
    {
        var profile = await thinkingDiscovery.ResolveProfileAsync(provider, cancellationToken);
        var selectedControl = profile.Toggle.ForRequest(enableThinking);
        OpenAiCompatibleRequestBuilder.ValidateModelCapabilities(profile, messages, function is not null,
            jsonSchema is not null, enableThinking is null ? ThinkingControl.Unknown
                : selectedControl with { OnValue = enableThinking.Value ? selectedControl.OnValue : selectedControl.OffValue });
        return await CountPlainPromptTokensAsync(
            OpenAiCompatibleEndpoint.For(provider),
            messages, cancellationToken, enableThinking, function,
            selectedControl, profile);
    }

    private async Task<int> CountPromptTokensAsync(
        OpenAiCompatibleEndpoint provider,
        IReadOnlyList<HarnessMessage> messages,
        string toolChoice,
        CancellationToken cancellationToken,
        IReadOnlyList<HarnessToolDefinition>? tools = null,
        ThinkingControl? thinkingControl = null,
        ProviderThinkingProfile? thinkingProfile = null,
        int mediaBudget = HarnessProviderLimits.MaxMediaInputBytes)
    {
        try
        {
            using var templateTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            templateTimeout.CancelAfter(provider.RequestTimeout);
            if (messages.Any(message => message.HasMediaInput))
                return await CountLlamaMediaPromptAsync(provider, OpenAiCompatibleRequestBuilder.SerializeApplyTemplateRequest(
                    messages, toolChoice, tools, thinkingControl, thinkingProfile, provider.Model, mediaBudget), templateTimeout.Token);
            var rendered = await ApplyTemplateAsync(provider, messages, toolChoice, templateTimeout.Token, tools, thinkingControl, thinkingProfile);
            return await TokenizeAsync(provider, rendered, templateTimeout.Token,
                HarnessProviderLimits.MaxConversationRequestBytes, MaxContextMeasurementResponseBytes);
        }
        catch (ProviderContextUnavailableException)
        {
            throw;
        }
        catch (Exception exception) when (
            exception is HttpRequestException
                or IOException
                or TimeoutException
                or JsonException
                or OverflowException
            || (exception is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            throw Wrapped("llama.cpp", "exact prompt counting", exception);
        }
    }

    private async Task<int> CountPlainPromptTokensAsync(
        OpenAiCompatibleEndpoint provider,
        IReadOnlyList<HarnessMessage> messages,
        CancellationToken cancellationToken,
        bool? enableThinking = null,
        HarnessFunctionDefinition? function = null,
        ThinkingControl? thinkingControl = null,
        ProviderThinkingProfile? thinkingProfile = null)
    {
        try
        {
            using var templateTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            templateTimeout.CancelAfter(provider.RequestTimeout);
            var payload = new Dictionary<string, object?>
            {
                ["messages"] = OpenAiChatMessageTranslator.Translate(messages, thinkingProfile),
                ["add_generation_prompt"] = true
            };
            if (messages.Any(message => message.HasMediaInput)) payload["model"] = provider.Model;
            (thinkingControl ?? ThinkingControl.Unknown).ForRequest(enableThinking).Apply(payload, enableThinking);
            OpenAiCompatibleRequestBuilder.AddPrivateFunction(payload, function);
            var requestBytes = JsonSerializer.SerializeToUtf8Bytes(payload);
            if (requestBytes.Length > HarnessProviderLimits.MaxProviderRequestBytes)
                throw new ProviderPromptMeasurementTooLargeException(
                    "llama.cpp prompt-measurement request exceeded the provider request limit.");
            if (messages.Any(message => message.HasMediaInput))
                return await CountLlamaMediaPromptAsync(provider, requestBytes, templateTimeout.Token);
            using var applied = await SendJsonAsync(
                provider,
                HttpMethod.Post,
                "apply-template",
                requestBytes,
                MaxTemplateResponseBytes,
                templateTimeout.Token,
                promptMeasurement: true);
            if (!applied.RootElement.TryGetProperty("prompt", out var prompt)
                || prompt.ValueKind != JsonValueKind.String)
            {
                throw new ProviderContextDiagnosticException(
                    "llama.cpp template rendering was unavailable.");
            }

            return await TokenizeAsync(provider, ReadText(prompt), templateTimeout.Token,
                HarnessProviderLimits.MaxProviderRequestBytes);
        }
        catch (ProviderContextUnavailableException)
        {
            throw;
        }
        catch (Exception exception) when (
            exception is HttpRequestException or IOException or TimeoutException or JsonException or OverflowException
            || (exception is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            throw Wrapped("llama.cpp", "exact prompt counting", exception);
        }
    }

    private static byte[] SerializePlainVllmTokenizeRequest(
        string model,
        IReadOnlyList<HarnessMessage> messages,
        bool? enableThinking,
        HarnessFunctionDefinition? function,
        ThinkingControl? thinkingControl,
        ProviderThinkingProfile? thinkingProfile = null)
    {
        var payload = new Dictionary<string, object?>
        {
            ["model"] = model,
            ["messages"] = OpenAiChatMessageTranslator.Translate(messages, thinkingProfile),
            ["add_generation_prompt"] = true,
            ["add_special_tokens"] = false
        };
        ThinkingControl.ApplyForPrompt(ProviderTypes.Vllm, payload, thinkingControl, enableThinking);
        OpenAiCompatibleRequestBuilder.AddPrivateFunction(payload, function);
        // Neither forced choice nor parallel decoding is part of TokenizeChatRequest.
        payload.Remove("tool_choice");
        payload.Remove("parallel_tool_calls");
        var bytes = JsonSerializer.SerializeToUtf8Bytes(payload);
        if (bytes.Length > HarnessProviderLimits.MaxProviderRequestBytes)
        {
            throw new ProviderPromptMeasurementTooLargeException(
                "vLLM token-count request exceeded the provider request limit.");
        }
        return bytes;
    }

    private async Task<PropsMetadata?> TryGetPropsMetadataAsync(OpenAiCompatibleEndpoint provider, CancellationToken cancellationToken, bool required = false)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(required ? provider.RequestTimeout : MinimumTimeout(CapabilityTimeout, provider.RequestTimeout));
            using var document = await GetJsonAsync(provider, "props", MaxMetadataResponseBytes, timeout.Token);
            var root = document.RootElement;
            int? context = null;
            if (root.TryGetProperty("default_generation_settings", out var defaults)
                && defaults.ValueKind == JsonValueKind.Object
                && defaults.TryGetProperty("n_ctx", out var contextElement))
            {
                context = PositiveInt32(contextElement);
            }

            var totalSlots = root.TryGetProperty("total_slots", out var slotsElement)
                ? PositiveInt32(slotsElement)
                : null;

            var compatible = root.TryGetProperty("chat_template_caps", out var caps)
                && caps.ValueKind == JsonValueKind.Object
                && TryGetTrue(caps, "supports_tools")
                && TryGetTrue(caps, "supports_tool_calls")
                && TryGetTrue(caps, "supports_system_role");
            return new(context, totalSlots, compatible
                ? new ProviderCompatibility(ProviderCompatibilityState.Compatible, null)
                : new ProviderCompatibility(
                    ProviderCompatibilityState.Incompatible,
                    "The configured llama.cpp model does not advertise required chat/tool capabilities."));
        }
        catch (Exception exception) when (IsProviderUnavailable(exception, cancellationToken))
        {
            if (required)
                throw Wrapped("llama.cpp", "props metadata discovery", exception);
            return null;
        }
    }

    private async Task<ModelMetadata?> TryGetModelMetadataAsync(
        OpenAiCompatibleEndpoint provider,
        CancellationToken cancellationToken,
        string providerLabel = "llama.cpp",
        bool required = false)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(required ? provider.RequestTimeout : MinimumTimeout(CapabilityTimeout, provider.RequestTimeout));
            using var document = await GetJsonAsync(
                provider, "v1/models", MaxMetadataResponseBytes, timeout.Token, providerLabel);
            var root = document.RootElement;
            int? context = null;
            var matchedModel = false;
            if (root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in data.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.Object
                        && item.TryGetProperty("id", out var id)
                        && id.ValueKind == JsonValueKind.String
                        && string.Equals(ReadText(id), provider.Model, StringComparison.Ordinal))
                    {
                        matchedModel = true;
                        context = TryGetRuntimeContext(item, out var runtimeContext) ? runtimeContext : null;
                        break;
                    }
                }
            }

            if (required && providerLabel == "vLLM")
            {
                if (data.ValueKind != JsonValueKind.Array)
                    throw new ProviderContextDiagnosticException("vLLM model metadata has no valid data array.");
                if (!matchedModel)
                    throw new ProviderContextDiagnosticException("vLLM configured model was absent from model metadata.");
                if (context is null)
                    throw new ProviderContextDiagnosticException("vLLM configured model metadata has no valid context maximum.");
            }

            var completionCapable = false;
            if (root.TryGetProperty("models", out var models)
                && models.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in models.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object
                        || !MatchesConfiguredModel(item, provider.Model))
                        continue;
                    completionCapable = item.TryGetProperty("capabilities", out var capabilities)
                        && capabilities.ValueKind == JsonValueKind.Array
                        && capabilities.EnumerateArray().Any(capability =>
                            capability.ValueKind == JsonValueKind.String
                            && ReadText(capability) == "completion");
                    break;
                }
            }
            return new(context, completionCapable);
        }
        catch (Exception exception) when (IsProviderUnavailable(exception, cancellationToken))
        {
            if (required)
                throw Wrapped(providerLabel, "model metadata discovery", exception);
            return null;
        }
    }

    private static bool MatchesConfiguredModel(JsonElement item, string model)
    {
        foreach (var propertyName in new[] { "model", "name" })
        {
            if (item.TryGetProperty(propertyName, out var value)
                && value.ValueKind == JsonValueKind.String
                && ReadText(value) == model)
                return true;
        }
        return false;
    }

    internal static TimeSpan MinimumTimeout(TimeSpan first, TimeSpan second) =>
        first <= second ? first : second;

    // A rendered template holds one marker per image or video, so only the server, which expands them exactly as
    // generation does, can count such a prompt.
    private async Task<int> CountLlamaMediaPromptAsync(OpenAiCompatibleEndpoint provider, byte[] requestBytes,
        CancellationToken cancellationToken)
    {
        try
        {
            using var document = await SendJsonAsync(provider, HttpMethod.Post, LlamaChatCountEndpoint, requestBytes,
                MaxTemplateResponseBytes, cancellationToken, promptMeasurement: true, visualInput: true);
            return TryReadInputTokens(document.RootElement, out var count) ? count
                : throw new ProviderContextDiagnosticException("llama.cpp returned no valid input token count.");
        }
        // llama.cpp answers media it cannot decode with HTTP 500. Without a status this is a refusal of the request,
        // not an outage that would pause the run and repeat it (ProviderTransientRetry.Classify).
        catch (ProviderContextDiagnosticException exception) when (exception.StatusCode == HttpStatusCode.InternalServerError)
        {
            throw new ProviderContextDiagnosticException(exception.Message, exception);
        }
    }

    internal static bool TryReadInputTokens(JsonElement root, out int count)
    {
        count = 0;
        return root.ValueKind == JsonValueKind.Object && root.TryGetProperty("input_tokens", out var value)
            && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out count) && count >= 0;
    }

    private async Task<string> ApplyTemplateAsync(
        OpenAiCompatibleEndpoint provider,
        IReadOnlyList<HarnessMessage> messages,
        string toolChoice,
        CancellationToken cancellationToken,
        IReadOnlyList<HarnessToolDefinition>? tools = null,
        ThinkingControl? thinkingControl = null,
        ProviderThinkingProfile? thinkingProfile = null)
    {
        var requestBytes = OpenAiCompatibleRequestBuilder.SerializeApplyTemplateRequest(
            messages, toolChoice, tools, thinkingControl, thinkingProfile);
        using var document = await SendJsonAsync(
            provider,
            HttpMethod.Post,
            "apply-template",
            requestBytes,
            MaxContextMeasurementResponseBytes,
            cancellationToken,
            promptMeasurement: true);
        if (!document.RootElement.TryGetProperty("prompt", out var prompt)
            || prompt.ValueKind != JsonValueKind.String)
        {
            throw new ProviderContextDiagnosticException("llama.cpp template rendering was unavailable.");
        }

        return ReadText(prompt);
    }

    private async Task<int> TokenizeAsync(OpenAiCompatibleEndpoint provider, string content,
        CancellationToken cancellationToken, int maxRequestBytes, int maxResponseBytes = MaxTemplateResponseBytes)
    {
        var requestBytes = JsonSerializer.SerializeToUtf8Bytes(new { content, add_special = true });
        if (requestBytes.Length > maxRequestBytes)
        {
            throw new ProviderPromptMeasurementTooLargeException("llama.cpp token-count request exceeded the provider request limit.");
        }

        using var document = await SendJsonAsync(
            provider,
            HttpMethod.Post,
            "tokenize",
            requestBytes,
            maxResponseBytes,
            cancellationToken,
            promptMeasurement: true);
        if (!document.RootElement.TryGetProperty("tokens", out var tokens)
            || tokens.ValueKind != JsonValueKind.Array)
        {
            throw new ProviderContextDiagnosticException("llama.cpp token counting was unavailable.");
        }

        var count = 0;
        foreach (var token in tokens.EnumerateArray())
        {
            if (token.ValueKind != JsonValueKind.Number || !token.TryGetInt64(out _))
            {
                throw new ProviderContextDiagnosticException("llama.cpp returned invalid token data.");
            }

            count = checked(count + 1);
        }

        return count;
    }

    private Task<JsonDocument> GetJsonAsync(
        OpenAiCompatibleEndpoint provider,
        string endpoint,
        int maxBytes,
        CancellationToken cancellationToken,
        string providerLabel = "llama.cpp") =>
        SendJsonAsync(provider, HttpMethod.Get, endpoint, null, maxBytes, cancellationToken, providerLabel);

    internal async Task<JsonDocument> SendJsonAsync(
        OpenAiCompatibleEndpoint provider,
        HttpMethod method,
        string endpoint,
        byte[]? requestBytes,
        int maxBytes,
        CancellationToken cancellationToken,
        string providerLabel = "llama.cpp",
        bool promptMeasurement = false,
        bool visualInput = false)
    {
        using var request = ProviderHttp.Request(provider.ProviderId, method, new Uri(provider.BaseUrl, endpoint));
        if (requestBytes is not null)
        {
            // Backstop only: each request kind is first bounded where it is built
            // (main-conversation or private/auxiliary request bound).
            var maximumRequestBytes = visualInput ? HarnessProviderLimits.MaxConversationRequestBytes + MediaLimits.EncodedBudget(MediaLimits.ModelCeilingBytes) : HarnessProviderLimits.MaxConversationRequestBytes;
            if (promptMeasurement && requestBytes.Length > maximumRequestBytes)
                throw new ProviderPromptMeasurementTooLargeException(
                    $"{providerLabel} prompt-measurement request exceeded the provider request limit.");
            request.Content = new ByteArrayContent(requestBytes);
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        }

        using var client = httpClientFactory.CreateClient(HttpClientName);
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            var retryAfter = ProviderHttp.RetryAfter(response, DateTimeOffset.UtcNow);
            if (visualInput)
                throw new ProviderContextDiagnosticException(
                    $"{providerLabel} rejected multimodal context measurement (HTTP {(int)response.StatusCode}); no generation request was sent. " +
                    "The live provider validates model modalities, media limits and context capacity; its configured limits are not advertised by the standard model API.")
                { StatusCode = response.StatusCode, RetryAfter = retryAfter };
            var detail = await RejectionDetailAsync(response, cancellationToken);
            throw new ProviderContextDiagnosticException($"{providerLabel} {endpoint} failed (HTTP {(int)response.StatusCode}).{detail}")
            { StatusCode = response.StatusCode, RetryAfter = retryAfter };
        }

        var mediaType = response.Content.Headers.ContentType?.MediaType;
        if (!string.Equals(mediaType, "application/json", StringComparison.OrdinalIgnoreCase))
        {
            throw new ProviderContextDiagnosticException($"{providerLabel} {endpoint} returned invalid context JSON data.");
        }

        if (response.Content.Headers.ContentLength is long length && length > maxBytes)
        {
            if (promptMeasurement)
                throw new ProviderPromptMeasurementTooLargeException(
                    $"{providerLabel} {endpoint} token-count response exceeded the {maxBytes}-byte measurement limit.");
            throw new ProviderContextDiagnosticException($"{providerLabel} context capability response exceeded its limit.");
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        await using var bounded = new BoundedReadStream(
            stream, maxBytes, static () => new ResponseTooLargeException());
        try
        {
            var document = await JsonDocument.ParseAsync(bounded, new JsonDocumentOptions
            {
                AllowTrailingCommas = false,
                AllowDuplicateProperties = false,
                CommentHandling = JsonCommentHandling.Disallow,
                MaxDepth = 32
            }, cancellationToken);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                document.Dispose();
                throw new ProviderContextDiagnosticException(
                    $"{providerLabel} {endpoint} response must be a JSON object.");
            }
            return document;
        }
        catch (ResponseTooLargeException exception) when (promptMeasurement)
        {
            throw new ProviderPromptMeasurementTooLargeException(
                $"{providerLabel} {endpoint} token-count response exceeded the {maxBytes}-byte measurement limit.", exception);
        }
        catch (Exception exception) when (exception is JsonException or ResponseTooLargeException)
        {
            throw new ProviderContextDiagnosticException(
                $"{providerLabel} {endpoint} returned invalid context JSON data.", exception);
        }
    }

    private static int? PositiveInt32(JsonElement element) =>
        element.ValueKind == JsonValueKind.Number
        && element.TryGetInt32(out var value)
        && value > 0
            ? value
            : null;

    private static string ReadText(JsonElement value)
    {
        try
        {
            var text = value.GetString()!;
            if (!TextBounds.IsPersistable(text))
                throw new ProviderContextDiagnosticException("Provider context data contains invalid Unicode text.");
            return text;
        }
        catch (InvalidOperationException exception)
        {
            throw new ProviderContextDiagnosticException("Provider context data contains invalid Unicode text.", exception);
        }
    }

    private static bool TryGetTrue(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value)
        && value.ValueKind is JsonValueKind.True;

    private static bool TryGetRuntimeContext(JsonElement model, out int context)
    {
        if (model.TryGetProperty("n_ctx", out var direct)
            && PositiveInt32(direct) is int directContext)
        {
            context = directContext;
            return true;
        }

        if (model.TryGetProperty("max_model_len", out var maximum)
            && PositiveInt32(maximum) is int maximumContext)
        {
            context = maximumContext;
            return true;
        }

        foreach (var containerName in new[] { "meta", "metadata" })
        {
            if (model.TryGetProperty(containerName, out var metadata)
                && metadata.ValueKind == JsonValueKind.Object
                && metadata.TryGetProperty("n_ctx", out var nested)
                && PositiveInt32(nested) is int nestedContext)
            {
                context = nestedContext;
                return true;
            }
        }

        context = 0;
        return false;
    }

    // A failed pre-turn request (metadata, counting) as a context diagnostic that keeps the HTTP status and Retry-After a provider
    // refused it with: ProviderTransientRetry.Classify reads them, so a 5xx or 429 is a retry or an outage pause, not a failed run.
    private static ProviderContextDiagnosticException Wrapped(string provider, string stage, Exception exception) =>
        new(ContextFailureMessage(provider, stage, exception), exception)
        {
            StatusCode = (exception as ProviderContextDiagnosticException)?.StatusCode,
            RetryAfter = (exception as ProviderContextDiagnosticException)?.RetryAfter
        };

    private static string ContextFailureMessage(string provider, string stage, Exception exception) =>
        exception switch
        {
            OperationCanceledException or TimeoutException => $"{provider} {stage} timed out.",
            _ when ProviderHttp.ConfigurationFault(exception) is { } fault => $"{provider} {stage} failed: {fault}",
            HttpRequestException or IOException => $"{provider} {stage} failed during HTTP transport.",
            ProviderContextUnavailableException => $"{provider} {stage} failed: {exception.Message}",
            _ => $"{provider} {stage} returned invalid data."
        };

    private static bool IsProviderUnavailable(Exception exception, CancellationToken callerToken) =>
        exception is HttpRequestException
            or IOException
            or TimeoutException
            or JsonException
            or ProviderContextUnavailableException
        || (exception is OperationCanceledException && !callerToken.IsCancellationRequested);

    private sealed class ResponseTooLargeException : Exception;
    private sealed record PropsMetadata(
        int? ContextMaximum,
        int? TotalSlots,
        ProviderCompatibility Compatibility);
    private sealed record ModelMetadata(int? ContextMaximum, bool CompletionCapable);
    private sealed record LlamaMetadata(ProviderMetadata Metadata, bool CompletionCapable);
    // A rejection's own reason (an OpenAI-style {"error":{"message"}} or {"error":"…"} body), whitespace-collapsed and cut
    // to RejectionDetailCharacters, or nothing. Without it a TensorFold tokenize 400 recorded only "HTTP 400" and the
    // request it refused could not be diagnosed (production, 2026-11-16).
    internal const int RejectionDetailCharacters = 300;
    private const int RejectionBodyBytes = 4096;

    internal static async Task<string> RejectionDetailAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            var buffer = new byte[RejectionBodyBytes];
            var read = 0;
            while (read < buffer.Length && await stream.ReadAsync(buffer.AsMemory(read), cancellationToken) is var count and > 0)
                read += count;
            using var document = JsonDocument.Parse(buffer.AsMemory(0, read));
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("error", out var error)) return "";
            var message = error.ValueKind == JsonValueKind.String ? error.GetString()
                : error.ValueKind == JsonValueKind.Object && error.TryGetProperty("message", out var text) && text.ValueKind == JsonValueKind.String
                    ? text.GetString() : null;
            if (string.IsNullOrWhiteSpace(message)) return "";
            var collapsed = TextBounds.Repair(string.Join(' ', message.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)));
            var runes = collapsed.EnumerateRunes().ToArray();
            return " Provider: " + (runes.Length <= RejectionDetailCharacters ? collapsed
                : string.Concat(runes.Take(RejectionDetailCharacters - 1).Select(rune => rune.ToString())) + "…");
        }
        catch (Exception exception) when (exception is JsonException or IOException or HttpRequestException or InvalidOperationException)
        {
            // A truncated, non-JSON or unreadable body (an unpaired surrogate is an InvalidOperationException) leaves the
            // status alone; it is a diagnostic, never the failure.
            return "";
        }
    }
}



internal sealed record HttpProviderModel(string Id, int? ContextMaximum);

// Its message is project-owned diagnostic text, with at most the provider's own bounded refusal reason
// (RejectionDetailAsync). Other HTTP body text, model output and transport exception messages never become part of it.
internal sealed class ProviderContextDiagnosticException(string message, Exception? inner = null)
    : ProviderContextUnavailableException(message, inner)
{
    // The provider's HTTP rejection status, when one was received, and the wait it asked for.
    internal HttpStatusCode? StatusCode { get; init; }
    internal TimeSpan? RetryAfter { get; init; }
}
