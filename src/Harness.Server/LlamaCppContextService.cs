using System.Net.Http.Headers;
using System.Text.Json;

internal sealed class LlamaCppContextService(
    IHttpClientFactory httpClientFactory,
    LlamaCppSettings settings,
    IRuntimeSettingsAccessor runtimeSettingsStore)
{
    internal const int MaxMetadataResponseBytes = 262_144;
    internal const int MaxTemplateResponseBytes = RunWorker.MaxProviderResponseBytes;
    private static readonly TimeSpan CapabilityTimeout = TimeSpan.FromSeconds(2);

    internal async Task<ProviderContextCapability> GetCapabilityAsync(CancellationToken cancellationToken)
        => (await GetMetadataAsync(cancellationToken)).Capability;

    internal Task<ProviderMetadata> GetMetadataAsync(CancellationToken cancellationToken) =>
        GetMetadataAsync(settings, cancellationToken);

    internal Task<ProviderMetadata> GetMetadataAsync(ProviderConfig provider, CancellationToken cancellationToken) =>
        GetMetadataAsync(new LlamaCppSettings(provider.RequireHttpBaseUrl(), provider.Model, provider.RequestTimeout), cancellationToken);

    internal async Task<IReadOnlyList<HttpProviderModel>> ListModelsAsync(
        ProviderConfig provider,
        CancellationToken cancellationToken)
    {
        var settings = new LlamaCppSettings(
            provider.RequireHttpBaseUrl(), provider.Model, provider.RequestTimeout);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(provider.RequestTimeout);
        using var document = await GetJsonAsync(
            settings,
            "v1/models",
            MaxMetadataResponseBytes,
            timeout.Token,
            provider.Type == ProviderTypes.Vllm ? "vLLM" : "llama.cpp");
        var root = document.RootElement;
        if (!root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
            throw new ProviderContextUnavailableException("Provider returned invalid model catalog data.");

        var result = new List<HttpProviderModel>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in data.EnumerateArray())
        {
            if (result.Count >= 1_000
                || item.ValueKind != JsonValueKind.Object
                || !item.TryGetProperty("id", out var idElement)
                || idElement.ValueKind != JsonValueKind.String
                || string.IsNullOrWhiteSpace(idElement.GetString())
                || idElement.GetString()!.Length > 1_024
                || !ids.Add(idElement.GetString()!))
                throw new ProviderContextUnavailableException("Provider returned invalid or oversized model catalog data.");

            result.Add(new(idElement.GetString()!,
                TryGetRuntimeContext(item, out var context) ? context : null));
        }
        return result;
    }

    private async Task<ProviderMetadata> GetMetadataAsync(LlamaCppSettings provider, CancellationToken cancellationToken)
    {
        var propsTask = TryGetPropsMetadataAsync(provider, cancellationToken);
        var modelsTask = TryGetModelContextAsync(provider, cancellationToken);
        await Task.WhenAll(propsTask, modelsTask);
        var props = await propsTask;
        var model = await modelsTask;
        var capability = props?.ContextMaximum is int propsContext && model is int modelContext
            && propsContext != modelContext
                ? new ProviderContextCapability("inconsistent", null)
                : (props?.ContextMaximum ?? model) is int maximum
                    ? new ProviderContextCapability("available", maximum)
                    : new ProviderContextCapability("unavailable", null);
        return new(capability, props?.Compatibility
            ?? new ProviderCompatibility("unavailable", "llama.cpp compatibility metadata was unavailable."));
    }

    internal async Task<ProviderMetadata> GetVllmMetadataAsync(
        ProviderConfig provider,
        CancellationToken cancellationToken)
    {
        var settings = new LlamaCppSettings(provider.RequireHttpBaseUrl(), provider.Model, provider.RequestTimeout);
        var context = await TryGetModelContextAsync(settings, cancellationToken, "vLLM");
        if (context is null)
        {
            return new(
                new ProviderContextCapability("unavailable", null),
                new ProviderCompatibility("unavailable", "vLLM model metadata was unavailable."));
        }

        try
        {
            await CountVllmPromptTokensAsync(
                provider,
                [new Dictionary<string, object?> { ["role"] = "system", ["content"] = string.Empty }],
                "auto",
                cancellationToken);
            return new(
                new ProviderContextCapability("available", context),
                new ProviderCompatibility("compatible", null));
        }
        catch (ProviderContextUnavailableException exception)
        {
            return new(
                new ProviderContextCapability("available", context),
                new ProviderCompatibility("incompatible", exception.Message));
        }
    }

    internal async Task<bool> HasLlamaCppCompletionCapabilityAsync(
        ProviderConfig provider,
        CancellationToken cancellationToken)
    {
        var settings = new LlamaCppSettings(provider.RequireHttpBaseUrl(), provider.Model, provider.RequestTimeout);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(MinimumTimeout(CapabilityTimeout, provider.RequestTimeout));
            using var document = await GetJsonAsync(
                settings, "v1/models", MaxMetadataResponseBytes, timeout.Token);
            if (!document.RootElement.TryGetProperty("models", out var models)
                || models.ValueKind != JsonValueKind.Array)
                return false;
            foreach (var item in models.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object
                    || !MatchesConfiguredModel(item, provider.Model))
                    continue;
                return item.TryGetProperty("capabilities", out var capabilities)
                    && capabilities.ValueKind == JsonValueKind.Array
                    && capabilities.EnumerateArray().Any(capability =>
                        capability.ValueKind == JsonValueKind.String
                        && capability.GetString() == "completion");
            }
            return false;
        }
        catch (Exception exception) when (IsProviderUnavailable(exception, cancellationToken))
        {
            return false;
        }
    }

    internal async Task<ProviderAdmission> GetVllmAdmissionAsync(
        ProviderConfig provider,
        IReadOnlyList<object> messages,
        string toolChoice,
        CancellationToken cancellationToken)
    {
        var metadata = await GetVllmMetadataAsync(provider, cancellationToken);
        if (metadata.Compatibility.Status != "compatible")
        {
            throw new ProviderContextUnavailableException(metadata.Compatibility.Detail!);
        }
        if (metadata.Capability.ContextMaximum is not int contextMaximum)
        {
            throw new ProviderContextUnavailableException("vLLM context metadata was unavailable.");
        }

        var promptTokens = await CountVllmPromptTokensAsync(provider, messages, toolChoice, cancellationToken);
        var reservedHeadroomTokens = (await runtimeSettingsStore.GetAsync(cancellationToken)).ReservedCompletionTokens;
        var availableCompletionTokens = (long)contextMaximum - promptTokens - reservedHeadroomTokens;
        if (availableCompletionTokens < 1)
        {
            throw new InvalidOperationException(
                $"Provider prompt requires {promptTokens} tokens in a {contextMaximum}-token context; " +
                $"{reservedHeadroomTokens} context tokens are reserved as headroom.");
        }

        return new(contextMaximum, promptTokens, checked((int)availableCompletionTokens));
    }

    internal async Task<int> CountVllmPromptTokensAsync(
        ProviderConfig provider,
        IReadOnlyList<object> messages,
        string toolChoice,
        CancellationToken cancellationToken)
    {
        var settings = new LlamaCppSettings(provider.RequireHttpBaseUrl(), provider.Model, provider.RequestTimeout);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(MinimumTimeout(CapabilityTimeout, provider.RequestTimeout));
            var requestBytes = LlamaCppRequestBuilder.SerializeVllmTokenizeRequest(
                provider.Model, messages, toolChoice);
            using var document = await SendJsonAsync(
                settings,
                HttpMethod.Post,
                "tokenize",
                requestBytes,
                MaxTemplateResponseBytes,
                timeout.Token,
                "vLLM");
            if (!document.RootElement.TryGetProperty("count", out var count)
                || count.ValueKind != JsonValueKind.Number
                || !count.TryGetInt32(out var tokenCount)
                || tokenCount < 0)
            {
                throw new ProviderContextUnavailableException("vLLM token counting was unavailable.");
            }

            return tokenCount;
        }
        catch (ProviderContextUnavailableException)
        {
            throw;
        }
        catch (Exception exception) when (
            exception is HttpRequestException
                or TimeoutException
                or JsonException
                or OverflowException
            || (exception is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            throw new ProviderContextUnavailableException(
                "vLLM exact prompt counting was unavailable.", exception);
        }
    }

    internal async Task<int> CountPlainVllmPromptTokensAsync(
        ProviderConfig provider,
        IReadOnlyList<object> messages,
        CancellationToken cancellationToken)
    {
        var providerSettings = new LlamaCppSettings(
            provider.RequireHttpBaseUrl(), provider.Model, provider.RequestTimeout);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(MinimumTimeout(CapabilityTimeout, provider.RequestTimeout));
            var requestBytes = SerializePlainVllmTokenizeRequest(provider.Model, messages);
            using var document = await SendJsonAsync(
                providerSettings,
                HttpMethod.Post,
                "tokenize",
                requestBytes,
                MaxTemplateResponseBytes,
                timeout.Token,
                "vLLM");
            if (!document.RootElement.TryGetProperty("count", out var count)
                || count.ValueKind != JsonValueKind.Number
                || !count.TryGetInt32(out var tokenCount)
                || tokenCount < 0)
            {
                throw new ProviderContextUnavailableException("vLLM token counting was unavailable.");
            }
            return tokenCount;
        }
        catch (ProviderContextUnavailableException)
        {
            throw;
        }
        catch (Exception exception) when (
            exception is HttpRequestException or TimeoutException or JsonException or OverflowException
            || (exception is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            throw new ProviderContextUnavailableException(
                "vLLM exact prompt counting was unavailable.", exception);
        }
    }

    internal async Task<ProviderCompatibility> GetCompatibilityAsync(CancellationToken cancellationToken)
        => (await GetMetadataAsync(cancellationToken)).Compatibility;

    internal async Task<ProviderAdmission> GetAdmissionAsync(
        IReadOnlyList<object> messages,
        CancellationToken cancellationToken) => await GetAdmissionAsync(settings, messages, cancellationToken);

    internal async Task<ProviderAdmission> GetAdmissionAsync(
        ProviderConfig provider,
        IReadOnlyList<object> messages,
        CancellationToken cancellationToken) => await GetAdmissionAsync(
            new LlamaCppSettings(provider.RequireHttpBaseUrl(), provider.Model, provider.RequestTimeout), messages, cancellationToken);

    internal async Task<ProviderAdmission> GetAdmissionAsync(
        ProviderConfig provider,
        IReadOnlyList<object> messages,
        string toolChoice,
        CancellationToken cancellationToken) => await GetAdmissionAsync(
            new LlamaCppSettings(provider.RequireHttpBaseUrl(), provider.Model, provider.RequestTimeout),
            messages,
            toolChoice,
            cancellationToken);

    internal async Task<ProviderAdmission> GetAdmissionAsync(
        LlamaCppSettings provider,
        IReadOnlyList<object> messages,
        CancellationToken cancellationToken)
        => await GetAdmissionAsync(provider, messages, "auto", cancellationToken);

    internal async Task<ProviderAdmission> GetAdmissionAsync(
        LlamaCppSettings provider,
        IReadOnlyList<object> messages,
        string toolChoice,
        CancellationToken cancellationToken)
    {
        var metadata = await GetMetadataAsync(provider, cancellationToken);
        var capability = metadata.Capability;
        var compatibility = metadata.Compatibility;
        if (compatibility.Status != "compatible")
        {
            throw new ProviderContextUnavailableException(compatibility.Detail!);
        }
        if (capability.ContextMaximum is not int contextMaximum)
        {
            throw new ProviderContextUnavailableException(
                capability.Status == "inconsistent"
                    ? "llama.cpp context metadata was inconsistent."
                    : "llama.cpp context metadata was unavailable.");
        }

        var promptTokens = await CountPromptTokensAsync(provider, messages, toolChoice, cancellationToken);
        var reservedHeadroomTokens = (await runtimeSettingsStore.GetAsync(cancellationToken)).ReservedCompletionTokens;
        var availableCompletionTokens = (long)contextMaximum - promptTokens - reservedHeadroomTokens;
        if (availableCompletionTokens < 1)
        {
            throw new InvalidOperationException(
                $"Provider prompt requires {promptTokens} tokens in a {contextMaximum}-token context; " +
                $"{reservedHeadroomTokens} context tokens are reserved as headroom.");
        }

        return new(contextMaximum, promptTokens, checked((int)availableCompletionTokens));
    }

    internal async Task<int> CountPromptTokensAsync(
        IReadOnlyList<object> messages,
        CancellationToken cancellationToken) => await CountPromptTokensAsync(settings, messages, cancellationToken);

    internal async Task<int> CountPromptTokensAsync(
        ProviderConfig provider,
        IReadOnlyList<object> messages,
        CancellationToken cancellationToken) => await CountPromptTokensAsync(
            new LlamaCppSettings(provider.RequireHttpBaseUrl(), provider.Model, provider.RequestTimeout), messages, cancellationToken);

    internal async Task<int> CountPlainPromptTokensAsync(
        ProviderConfig provider,
        IReadOnlyList<object> messages,
        CancellationToken cancellationToken) => await CountPlainPromptTokensAsync(
            new LlamaCppSettings(provider.RequireHttpBaseUrl(), provider.Model, provider.RequestTimeout),
            messages,
            cancellationToken);

    private async Task<int> CountPromptTokensAsync(
        LlamaCppSettings provider,
        IReadOnlyList<object> messages,
        CancellationToken cancellationToken) =>
        await CountPromptTokensAsync(provider, messages, "auto", cancellationToken);

    private async Task<int> CountPromptTokensAsync(
        LlamaCppSettings provider,
        IReadOnlyList<object> messages,
        string toolChoice,
        CancellationToken cancellationToken)
    {
        try
        {
            using var templateTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            templateTimeout.CancelAfter(CapabilityTimeout);
            var rendered = await ApplyTemplateAsync(provider, messages, toolChoice, templateTimeout.Token);
            using var tokenizeTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            tokenizeTimeout.CancelAfter(CapabilityTimeout);
            return await TokenizeAsync(provider, rendered, tokenizeTimeout.Token);
        }
        catch (ProviderContextUnavailableException)
        {
            throw;
        }
        catch (Exception exception) when (
            exception is HttpRequestException
                or TimeoutException
                or JsonException
                or OverflowException
            || (exception is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            throw new ProviderContextUnavailableException(
                "llama.cpp exact prompt counting was unavailable.", exception);
        }
    }

    private async Task<int> CountPlainPromptTokensAsync(
        LlamaCppSettings provider,
        IReadOnlyList<object> messages,
        CancellationToken cancellationToken)
    {
        try
        {
            using var templateTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            templateTimeout.CancelAfter(CapabilityTimeout);
            var requestBytes = JsonSerializer.SerializeToUtf8Bytes(new
            {
                messages,
                add_generation_prompt = true
            });
            using var applied = await SendJsonAsync(
                provider,
                HttpMethod.Post,
                "apply-template",
                requestBytes,
                MaxTemplateResponseBytes,
                templateTimeout.Token);
            if (!applied.RootElement.TryGetProperty("prompt", out var prompt)
                || prompt.ValueKind != JsonValueKind.String)
            {
                throw new ProviderContextUnavailableException(
                    "llama.cpp template rendering was unavailable.");
            }

            using var tokenizeTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            tokenizeTimeout.CancelAfter(CapabilityTimeout);
            return await TokenizeAsync(provider, prompt.GetString()!, tokenizeTimeout.Token);
        }
        catch (ProviderContextUnavailableException)
        {
            throw;
        }
        catch (Exception exception) when (
            exception is HttpRequestException or TimeoutException or JsonException or OverflowException
            || (exception is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            throw new ProviderContextUnavailableException(
                "llama.cpp exact prompt counting was unavailable.", exception);
        }
    }

    private static byte[] SerializePlainVllmTokenizeRequest(
        string model,
        IReadOnlyList<object> messages)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new
        {
            model,
            messages,
            add_generation_prompt = true,
            add_special_tokens = false
        });
        if (bytes.Length > RunWorker.MaxProviderRequestBytes)
        {
            throw new ProviderContextUnavailableException(
                "vLLM token-count request exceeded the provider request limit.");
        }
        return bytes;
    }

    private async Task<PropsMetadata?> TryGetPropsMetadataAsync(LlamaCppSettings provider, CancellationToken cancellationToken)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(MinimumTimeout(CapabilityTimeout, provider.RequestTimeout));
            using var document = await GetJsonAsync(provider, "props", MaxMetadataResponseBytes, timeout.Token);
            var root = document.RootElement;
            int? context = null;
            if (root.TryGetProperty("default_generation_settings", out var defaults)
                && defaults.ValueKind == JsonValueKind.Object
                && defaults.TryGetProperty("n_ctx", out var contextElement))
            {
                context = PositiveInt32(contextElement);
            }

            var compatible = root.TryGetProperty("chat_template_caps", out var caps)
                && caps.ValueKind == JsonValueKind.Object
                && TryGetTrue(caps, "supports_tools")
                && TryGetTrue(caps, "supports_tool_calls")
                && TryGetTrue(caps, "supports_system_role");
            return new(context, compatible
                ? new ProviderCompatibility("compatible", null)
                : new ProviderCompatibility("incompatible", "The configured llama.cpp model does not advertise required chat/tool capabilities."));
        }
        catch (Exception exception) when (IsProviderUnavailable(exception, cancellationToken))
        {
            return null;
        }
    }

    private async Task<int?> TryGetModelContextAsync(
        LlamaCppSettings provider,
        CancellationToken cancellationToken,
        string providerLabel = "llama.cpp")
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(MinimumTimeout(CapabilityTimeout, provider.RequestTimeout));
            using var document = await GetJsonAsync(
                provider, "v1/models", MaxMetadataResponseBytes, timeout.Token, providerLabel);
            var root = document.RootElement;
            if (!root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            foreach (var item in data.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object
                    || !item.TryGetProperty("id", out var id)
                    || id.ValueKind != JsonValueKind.String
                    || !string.Equals(id.GetString(), provider.Model, StringComparison.Ordinal))
                {
                    continue;
                }

                if (TryGetRuntimeContext(item, out var context))
                {
                    return context;
                }
            }

            return null;
        }
        catch (Exception exception) when (IsProviderUnavailable(exception, cancellationToken))
        {
            return null;
        }
    }

    private static bool MatchesConfiguredModel(JsonElement item, string model)
    {
        foreach (var propertyName in new[] { "model", "name" })
        {
            if (item.TryGetProperty(propertyName, out var value)
                && value.ValueKind == JsonValueKind.String
                && value.GetString() == model)
                return true;
        }
        return false;
    }

    private static TimeSpan MinimumTimeout(TimeSpan first, TimeSpan second) =>
        first <= second ? first : second;

    private async Task<string> ApplyTemplateAsync(
        LlamaCppSettings provider,
        IReadOnlyList<object> messages,
        string toolChoice,
        CancellationToken cancellationToken)
    {
        var requestBytes = LlamaCppRequestBuilder.SerializeApplyTemplateRequest(messages, toolChoice);
        using var document = await SendJsonAsync(
            provider,
            HttpMethod.Post,
            "apply-template",
            requestBytes,
            MaxTemplateResponseBytes,
            cancellationToken);
        if (!document.RootElement.TryGetProperty("prompt", out var prompt)
            || prompt.ValueKind != JsonValueKind.String)
        {
            throw new ProviderContextUnavailableException("llama.cpp template rendering was unavailable.");
        }

        return prompt.GetString()!;
    }

    private async Task<int> TokenizeAsync(LlamaCppSettings provider, string content, CancellationToken cancellationToken)
    {
        var requestBytes = JsonSerializer.SerializeToUtf8Bytes(new { content, add_special = true });
        if (requestBytes.Length > RunWorker.MaxProviderRequestBytes)
        {
            throw new ProviderContextUnavailableException("llama.cpp token-count request exceeded the provider request limit.");
        }

        using var document = await SendJsonAsync(
            provider,
            HttpMethod.Post,
            "tokenize",
            requestBytes,
            MaxTemplateResponseBytes,
            cancellationToken);
        if (!document.RootElement.TryGetProperty("tokens", out var tokens)
            || tokens.ValueKind != JsonValueKind.Array)
        {
            throw new ProviderContextUnavailableException("llama.cpp token counting was unavailable.");
        }

        var count = 0;
        foreach (var token in tokens.EnumerateArray())
        {
            if (token.ValueKind != JsonValueKind.Number || !token.TryGetInt64(out _))
            {
                throw new ProviderContextUnavailableException("llama.cpp returned invalid token data.");
            }

            count = checked(count + 1);
        }

        return count;
    }

    private Task<JsonDocument> GetJsonAsync(
        LlamaCppSettings provider,
        string endpoint,
        int maxBytes,
        CancellationToken cancellationToken,
        string providerLabel = "llama.cpp") =>
        SendJsonAsync(provider, HttpMethod.Get, endpoint, null, maxBytes, cancellationToken, providerLabel);

    private async Task<JsonDocument> SendJsonAsync(
        LlamaCppSettings provider,
        HttpMethod method,
        string endpoint,
        byte[]? requestBytes,
        int maxBytes,
        CancellationToken cancellationToken,
        string providerLabel = "llama.cpp")
    {
        using var request = new HttpRequestMessage(method, new Uri(provider.BaseUrl, endpoint));
        if (requestBytes is not null)
        {
            request.Content = new ByteArrayContent(requestBytes);
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        }

        using var client = httpClientFactory.CreateClient("llama.cpp");
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw new ProviderContextUnavailableException($"{providerLabel} context capability was unavailable.");
        }

        var mediaType = response.Content.Headers.ContentType?.MediaType;
        if (!string.Equals(mediaType, "application/json", StringComparison.OrdinalIgnoreCase))
        {
            throw new ProviderContextUnavailableException($"{providerLabel} returned invalid context capability data.");
        }

        if (response.Content.Headers.ContentLength is long length && length > maxBytes)
        {
            throw new ProviderContextUnavailableException($"{providerLabel} context capability response exceeded its limit.");
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        await using var bounded = new BoundedReadStream(stream, maxBytes);
        try
        {
            return await JsonDocument.ParseAsync(bounded, new JsonDocumentOptions
            {
                AllowTrailingCommas = false,
                CommentHandling = JsonCommentHandling.Disallow,
                MaxDepth = 32
            }, cancellationToken);
        }
        catch (Exception exception) when (exception is JsonException or ResponseTooLargeException)
        {
            throw new ProviderContextUnavailableException(
                $"{providerLabel} returned invalid context capability data.", exception);
        }
    }

    private static int? PositiveInt32(JsonElement element) =>
        element.ValueKind == JsonValueKind.Number
        && element.TryGetInt32(out var value)
        && value > 0
            ? value
            : null;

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

    private static bool IsProviderUnavailable(Exception exception, CancellationToken callerToken) =>
        exception is HttpRequestException
            or TimeoutException
            or JsonException
            or ProviderContextUnavailableException
        || (exception is OperationCanceledException && !callerToken.IsCancellationRequested);

    private sealed class BoundedReadStream(Stream inner, int maxBytes) : Stream
    {
        private int _read;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var allowed = Math.Min(buffer.Length, maxBytes + 1 - _read);
            if (allowed <= 0) throw new ResponseTooLargeException();
            var read = await inner.ReadAsync(buffer[..allowed], cancellationToken);
            _read += read;
            if (_read > maxBytes) throw new ResponseTooLargeException();
            return read;
        }
        protected override void Dispose(bool disposing)
        {
            if (disposing) inner.Dispose();
            base.Dispose(disposing);
        }
        public override async ValueTask DisposeAsync()
        {
            await inner.DisposeAsync();
            GC.SuppressFinalize(this);
        }
    }

    private sealed class ResponseTooLargeException : Exception;
    private sealed record PropsMetadata(int? ContextMaximum, ProviderCompatibility Compatibility);
}

internal sealed record ProviderCompatibility(string Status, string? Detail);
internal sealed record ProviderMetadata(ProviderContextCapability Capability, ProviderCompatibility Compatibility);
internal sealed record ProviderAdmission(int ContextMaximum, int PromptTokens, int CompletionTokens);
internal sealed record HttpProviderModel(string Id, int? ContextMaximum);

internal sealed record ProviderContextCapability(
    string Status,
    int? ContextMaximum);

internal sealed class ProviderContextUnavailableException : Exception
{
    internal ProviderContextUnavailableException(string message) : base(message) { }
    internal ProviderContextUnavailableException(string message, Exception innerException) : base(message, innerException) { }
}
