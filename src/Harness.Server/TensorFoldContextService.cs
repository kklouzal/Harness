using System.Text.Json;

// Exact measurement comes from the versioned Harness launcher running inside
// TensorFold, not a local approximation of its tokenizer or image expansion.
internal sealed class TensorFoldContextService(
    OpenAiCompatibleContextService contextService,
    ThinkingControlDiscovery thinkingDiscovery)
{
    internal OpenAiCompatibleContextService Shared => contextService;

    internal async Task<IReadOnlyList<ProviderModel>> ListModelsAsync(
        ProviderConfig provider, CancellationToken cancellationToken)
    {
        using var models = await SendAsync(provider, "v1/models", null, cancellationToken);
        var result = ReadModels(models.RootElement);
        var selected = result.FirstOrDefault(model => model.Id == provider.Model)
            ?? (result.Count == 1 ? result[0] : null);
        // Without conversations the model needs no chat template, so its thinking controls are not probed.
        if (selected is null || !ProviderUsage.ServesConversations(provider.UseFor)) return result;
        using var health = await SendAsync(provider, "health", null, cancellationToken);
        var context = ReadContext(health.RootElement);
        var profile = await thinkingDiscovery.ResolveProfileAsync(
            provider with { Model = selected.Id }, cancellationToken);
        return result.Select(model => model.Id == selected.Id
            ? model with
            {
                ContextMaximum = context,
                SupportedReasoningEfforts = profile.ToolChatSelections,
                ReasoningEffortAliases = profile.ToolChatReasoningEffortAliases
            }
            : model).ToArray();
    }

    internal async Task<ProviderMetadata> GetMetadataAsync(
        ProviderConfig provider, CancellationToken cancellationToken)
    {
        ProviderContextCapability capability = new(ProviderContextState.Unavailable, null);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(provider.RequestTimeout < TimeSpan.FromSeconds(2)
                ? provider.RequestTimeout : TimeSpan.FromSeconds(2));
            var metadata = await GetOrchestrationMetadataAsync(provider, timeout.Token);
            capability = metadata.Capability;
            if (!ProviderUsage.ServesConversations(provider.UseFor))
                return metadata with { Compatibility = new(ProviderCompatibilityState.Unavailable, OpenAiCompatibleContextService.NotUsedForConversations) };
            // Metadata checks the required endpoint without optional thinking probes.
            var payload = OpenAiCompatibleRequestBuilder.SerializeChatRequest(
                provider.Model, [HarnessMessage.User("Harness compatibility probe.")],
                stream: false, maxCompletionTokens: 1, tools: [], providerType: provider.Type, omitTokenIds: true);
            await CountAsync(provider, payload, timeout.Token);
            return metadata;
        }
        catch (Exception exception) when (exception is ProviderContextUnavailableException
            or HttpRequestException or IOException or TimeoutException
            || exception is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return new(capability, new(ProviderCompatibilityState.Unavailable,
                "TensorFold requires the Harness compatibility launcher with exact /v1/tokenize support; "
                + "no stock TensorFold launch flag provides it. "
                + (exception is ProviderContextUnavailableException ? exception.Message : "Provider metadata was unavailable.")));
        }
    }

    internal async Task<ProviderMetadata> GetOrchestrationMetadataAsync(
        ProviderConfig provider, CancellationToken cancellationToken)
    {
        // Both reads precede a provider step's admission (ProviderMetadataCache), so they share one round trip. The catalog's
        // outcome (its failure, or the configured model's absence) keeps precedence over the health read's, as
        // when the reads were sequential.
        var modelsRead = SendAsync(provider, "v1/models", null, cancellationToken);
        var healthRead = SendAsync(provider, "health", null, cancellationToken);
        try { await Task.WhenAll(modelsRead, healthRead); }
        catch
        {
            if (healthRead.IsCompletedSuccessfully) healthRead.Result.Dispose();
            using (var catalog = await modelsRead) RequireConfiguredModel(catalog, provider);
            throw;
        }
        using var models = modelsRead.Result;
        using var health = healthRead.Result;
        RequireConfiguredModel(models, provider);
        return new(new(ProviderContextState.Available, ReadContext(health.RootElement)),
            new(ProviderCompatibilityState.Compatible, null));
    }

    private static void RequireConfiguredModel(JsonDocument models, ProviderConfig provider)
    {
        if (!ReadModels(models.RootElement).Any(model => model.Id == provider.Model))
            throw new ProviderContextDiagnosticException("TensorFold configured model was absent from model metadata.");
    }

    internal async Task<int> CountPromptTokensAsync(
        ProviderConfig provider, IReadOnlyList<HarnessMessage> messages,
        HarnessToolChoice toolChoice, IReadOnlyList<HarnessToolDefinition> tools,
        CancellationToken cancellationToken, string? reasoningEffort = null, int? thinkingTokenBudget = null,
        Action<int>? servedContext = null)
    {
        if (thinkingTokenBudget is < -1) throw new ArgumentOutOfRangeException(nameof(thinkingTokenBudget));
        var profile = await thinkingDiscovery.ResolveProfileAsync(provider, cancellationToken);
        var control = reasoningEffort is null ? ThinkingControl.Unknown : profile.Select(reasoningEffort);
        var payload = OpenAiCompatibleRequestBuilder.SerializeChatRequest(
            provider.Model, messages, stream: false, maxCompletionTokens: 1,
            mediaBudget: MediaLimits.Resolve(provider.ConfigurationJson, null).EncodedBudget,
            toolChoice: toolChoice switch
            {
                HarnessToolChoice.Auto => "auto",
                HarnessToolChoice.Required => "required",
                _ => throw new ArgumentOutOfRangeException(nameof(toolChoice))
            }, tools: tools, thinkingControl: control,
            thinkingTokenBudget: thinkingTokenBudget, thinkingTokenBudgetFieldName: "thinking_budget",
            thinkingProfile: profile, providerType: provider.Type, omitTokenIds: true);
        return await CountAsync(provider, payload, cancellationToken, messages.Any(message => message.HasMediaInput), servedContext);
    }

    internal async Task<int> CountPlainPromptTokensAsync(
        ProviderConfig provider, IReadOnlyList<HarnessMessage> messages,
        HarnessTextCompletionOptions? options, CancellationToken cancellationToken)
    {
        if (options is not null) ProviderCompletionOptionsContract.ValidateMeasurement(options);
        var profile = await thinkingDiscovery.ResolveProfileAsync(provider, cancellationToken);
        var control = profile.Toggle.ForRequest(options?.EnableThinking);
        var payload = OpenAiCompatibleRequestBuilder.SerializePlainChatRequest(
            provider.Model, messages, 1, enableThinking: options?.EnableThinking,
            jsonSchema: options?.JsonSchema, function: options?.Function,
            thinkingControl: control,
            thinkingTokenBudget: options?.ThinkingTokenBudget, thinkingTokenBudgetFieldName: "thinking_budget",
            thinkingProfile: profile, providerType: provider.Type, omitTokenIds: true);
        return await CountAsync(provider, payload, cancellationToken);
    }

    internal async Task<bool> ProbeRuntimeSystemMessageAsync(
        ProviderConfig provider, CancellationToken cancellationToken,
        IReadOnlyList<HarnessToolDefinition>? tools = null)
    {
        const string first = "HARNESS_TENSORFOLD_SYSTEM_BEGIN";
        const string late = "HARNESS_TENSORFOLD_SYSTEM_LATE";
        const string afterTools = "HARNESS_TENSORFOLD_SYSTEM_AFTER_TOOLS";
        var messages = new[]
        {
            HarnessMessage.Instruction(first), HarnessMessage.User("Earlier user message."),
            HarnessMessage.Assistant("Earlier reply."), HarnessMessage.RuntimeInstruction(late),
            HarnessMessage.User("Current user message."),
            HarnessMessage.Assistant(null, [new HarnessToolCall("probe", ContextTools.StatusName, "{}")]),
            HarnessMessage.ToolResult("probe", "Completed probe tool."),
            HarnessMessage.Guidance(afterTools, systemRole: true)
        };
        var serialized = OpenAiCompatibleRequestBuilder.SerializeChatRequest(
            provider.Model, messages, false, 1, tools: tools, providerType: provider.Type,
            mediaBudget: MediaLimits.Resolve(provider.ConfigurationJson, null).EncodedBudget);
        var payload = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(serialized)!;
        payload["return_prompt"] = JsonSerializer.SerializeToElement(true);
        JsonDocument document;
        try
        {
            document = await SendAsync(provider, "v1/tokenize", JsonSerializer.SerializeToUtf8Bytes(payload),
                cancellationToken, promptMeasurement: true,
                timeoutOverride: OpenAiCompatibleContextService.MinimumTimeout(
                    OpenAiCompatibleContextService.CapabilityTimeout, provider.RequestTimeout));
        }
        catch (ProviderContextDiagnosticException exception) when (exception.StatusCode is { } status
            && OpenAiCompatibleContextService.IsDefinitiveTemplateRejection(status))
        {
            // As for llama.cpp/vLLM: a template that rejects the late placement is a
            // definitive (cacheable) "unsupported", not a transient probe failure.
            return false;
        }
        using var owned = document;
        if (!document.RootElement.TryGetProperty("prompt", out var value) || value.ValueKind != JsonValueKind.String)
            throw new ProviderContextDiagnosticException(
                "TensorFold returned invalid runtime-system-message capability data.");
        var prompt = ReadText(value);
        var firstIndex = prompt.IndexOf(first, StringComparison.Ordinal);
        var lateIndex = prompt.IndexOf(late, StringComparison.Ordinal);
        var toolIndex = prompt.IndexOf(afterTools, StringComparison.Ordinal);
        return firstIndex >= 0 && lateIndex > firstIndex && toolIndex > lateIndex;
    }

    // servedContext: told the context window this reply names, which can be newer than metadata read earlier.
    private async Task<int> CountAsync(ProviderConfig provider, byte[] payload,
        CancellationToken cancellationToken, bool visualInput = false, Action<int>? servedContext = null)
    {
        using var document = await SendAsync(provider, "v1/tokenize", payload, cancellationToken,
            promptMeasurement: true, visualInput: visualInput);
        var root = document.RootElement;
        if (!root.TryGetProperty("harness_tokenizer_version", out var version)
            || version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out var revision) || revision != 1
            || !root.TryGetProperty("model", out var model) || model.ValueKind != JsonValueKind.String
            || ReadText(model) != provider.Model
            || !root.TryGetProperty("context_length", out var context) || context.ValueKind != JsonValueKind.Number
            || !context.TryGetInt32(out var maximum) || maximum <= 0
            || !root.TryGetProperty("count", out var count) || count.ValueKind != JsonValueKind.Number
            || !count.TryGetInt32(out var result) || result < 0)
            throw new ProviderContextDiagnosticException("TensorFold tokenize response has no valid non-negative integer count.");
        servedContext?.Invoke(maximum);
        return result;
    }

    private async Task<JsonDocument> SendAsync(ProviderConfig provider, string endpoint,
        byte[]? payload, CancellationToken cancellationToken, bool promptMeasurement = false, bool visualInput = false,
        TimeSpan? timeoutOverride = null)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(timeoutOverride ?? provider.RequestTimeout);
            return await contextService.SendJsonAsync(
                new(TensorFoldEndpoint.Root(provider), provider.Model, provider.RequestTimeout, provider.Id),
                payload is null ? HttpMethod.Get : HttpMethod.Post, endpoint, payload,
                promptMeasurement ? OpenAiCompatibleContextService.MaxTemplateResponseBytes
                    : OpenAiCompatibleContextService.MaxMetadataResponseBytes,
                timeout.Token, "TensorFold", promptMeasurement, visualInput);
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or TimeoutException
            || exception is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            throw new ProviderContextDiagnosticException(ProviderHttp.ConfigurationFault(exception) is { } fault
                ? $"TensorFold context metadata or exact prompt counting was unavailable. {fault}"
                : "TensorFold context metadata or exact prompt counting was unavailable.", exception);
        }
    }

    private static int ReadContext(JsonElement health)
    {
        if (!health.TryGetProperty("ok", out var ok) || ok.ValueKind != JsonValueKind.True
            || !health.TryGetProperty("backend", out var backend) || backend.ValueKind != JsonValueKind.String
            || !TensorFoldEndpoint.IsServerName(ReadText(backend))
            || !health.TryGetProperty("context_length", out var context)
            || context.ValueKind != JsonValueKind.Number || !context.TryGetInt32(out var maximum) || maximum <= 0)
            throw new ProviderContextDiagnosticException("TensorFold health metadata has no valid runtime context maximum.");
        return maximum;
    }

    private static IReadOnlyList<ProviderModel> ReadModels(JsonElement root)
    {
        if (!root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array
            || data.GetArrayLength() > 1000)
            throw new ProviderContextDiagnosticException("TensorFold model metadata has no valid data array.");
        var models = new List<ProviderModel>();
        foreach (var item in data.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("id", out var id)
                || id.ValueKind != JsonValueKind.String)
                throw new ProviderContextDiagnosticException("TensorFold model metadata has an invalid model identity.");
            var identity = ReadText(id);
            if (!ProviderResultContract.ValidText(identity, ProviderConfig.MaxModelLength))
                throw new ProviderContextDiagnosticException("TensorFold model metadata has an invalid model identity.");
            models.Add(new(identity));
        }
        return ProviderModelCatalogContract.Normalize(models);
    }

    private static string ReadText(JsonElement value)
    {
        try
        {
            var text = value.GetString()!;
            if (!TextBounds.IsPersistable(text))
                throw new ProviderContextDiagnosticException("TensorFold metadata contains invalid Unicode text.");
            return text;
        }
        catch (InvalidOperationException exception)
        {
            throw new ProviderContextDiagnosticException("TensorFold metadata contains invalid Unicode text.", exception);
        }
    }
}
