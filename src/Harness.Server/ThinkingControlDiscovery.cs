using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;

// A rendering difference establishes a template control, not a guarantee of model compliance.
internal sealed record ThinkingControl(string? Keyword, JsonElement? OnValue = null,
    JsonElement? OffValue = null, bool IsTopLevel = false, string Source = "unknown")
{
    internal static readonly ThinkingControl Unknown = new((string?)null);
    internal static readonly ThinkingControl Legacy = Boolean("enable_thinking", "unverified-legacy");
    internal static ThinkingControl Boolean(string keyword, string source) =>
        new(keyword, JsonSerializer.SerializeToElement(true), JsonSerializer.SerializeToElement(false), Source: source);
    internal static ThinkingControl ReasoningEffort(string effort, string source = "selected") =>
        new("reasoning_effort", JsonSerializer.SerializeToElement(effort), IsTopLevel: true, Source: source);

    internal ThinkingControl ForRequest(bool? enabled) => Keyword is null && enabled.HasValue ? Legacy : this;

    internal void Apply(Dictionary<string, object?> payload, bool? enabled)
    {
        if (Keyword is null || enabled is null) return;
        var value = enabled.Value ? OnValue : OffValue;
        if (value is null) return;
        if (IsTopLevel) payload[Keyword] = value.Value;
        else
        {
            if (!payload.TryGetValue("chat_template_kwargs", out var existing))
                payload["chat_template_kwargs"] = existing = new Dictionary<string, object?>();
            if (existing is not Dictionary<string, object?> kwargs)
                throw new InvalidOperationException("Thinking controls require dictionary template arguments.");
            kwargs[Keyword] = value.Value;
        }
    }
}

internal sealed class ThinkingControlDiscovery(IHttpClientFactory httpClientFactory, ILogger<ThinkingControlDiscovery>? logger = null, TimeProvider? timeProvider = null)
{
    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;
    // Identity, not record equality: one immutable provider snapshot keeps one rendering contract.
    private readonly ConditionalWeakTable<ProviderConfig, PinnedControl> snapshots = new();
    private sealed class PinnedControl
    {
        internal readonly SemaphoreSlim Gate = new(1, 1);
        internal ThinkingControl? Control;
    }
    private readonly object cacheLock = new();
    private readonly Dictionary<(Guid Id, string Type, Uri? Url, string Model, string Config),
        CacheEntry> cache = new();
    private readonly Dictionary<(Guid Id, string Type, Uri? Url, string Model, string Config),
        EffortCacheEntry> effortCache = new();
    private sealed class CacheEntry
    {
        internal readonly SemaphoreSlim Gate = new(1, 1);
        internal DateTimeOffset Expires;
        internal ThinkingControl Control = ThinkingControl.Unknown;
        internal int Users;
    }
    private sealed class EffortCacheEntry
    {
        internal readonly SemaphoreSlim Gate = new(1, 1);
        internal DateTimeOffset Expires;
        internal IReadOnlyList<string> Efforts = [];
        internal int Users;
    }
    private const int MaximumEntries = 256;
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(4);
    private static readonly string[] ReasoningEffortCandidates =
        ["minimal", "low", "medium", "high", "xhigh", "max"];

    internal static bool ValidateConfiguration(JsonElement configuration, out string? error)
    {
        error = null;
        if (configuration.ValueKind != JsonValueKind.Object)
        {
            error = "Provider configuration must be an object.";
            return false;
        }
        var keys = new[] { "thinkingKeyword", "thinkingOnValue", "thinkingOffValue", "thinkingTopLevel" };
        var present = keys.Count(key => configuration.TryGetProperty(key, out _));
        if (present == 0 || present == 1 && configuration.TryGetProperty("thinkingTopLevel", out var alone)
            && alone.ValueKind == JsonValueKind.False) return true;
        if (!configuration.TryGetProperty("thinkingKeyword", out var keyword)
            || keyword.ValueKind != JsonValueKind.String
            || !Regex.IsMatch(keyword.GetString()!, "^[A-Za-z_][A-Za-z0-9_]{0,63}\\z", RegexOptions.CultureInvariant)
            || !TryScalar(configuration, "thinkingOnValue", out var on)
            || !TryScalar(configuration, "thinkingOffValue", out var off)
            || JsonElement.DeepEquals(on, off))
        {
            error = "Thinking overrides require an identifier and distinct JSON scalar on/off values.";
            return false;
        }
        if (keyword.GetString() is "messages" or "tools" or "documents" or "model"
            or "bos_token" or "eos_token" or "add_generation_prompt" or "continue_final_message")
        {
            error = "Thinking overrides cannot replace prompt inputs or template framing.";
            return false;
        }
        if (configuration.TryGetProperty("thinkingTopLevel", out var top)
            && top.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            error = "Thinking top-level placement must be boolean.";
            return false;
        }
        // Top-level overrides must not overwrite authentication, routing, or generation contracts.
        if (top.ValueKind == JsonValueKind.True && keyword.GetString() is not
            ("reasoning_effort" or "reasoning_budget" or "thinking_budget" or "thinking_token_budget"))
        {
            error = "Top-level thinking controls must use a recognized reasoning field.";
            return false;
        }
        return true;
    }

    private static bool TryScalar(JsonElement configuration, string key, out JsonElement value)
    {
        value = default;
        if (!configuration.TryGetProperty(key, out var text) || text.ValueKind != JsonValueKind.String
            || text.GetString() is not { Length: > 0 and <= 128 } json) return false;
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind is not (JsonValueKind.String or JsonValueKind.Number
                or JsonValueKind.True or JsonValueKind.False)) return false;
            value = document.RootElement.Clone();
            return true;
        }
        catch (JsonException) { return false; }
    }

    internal async Task<ThinkingControl> ResolveAsync(ProviderConfig provider, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var pinned = snapshots.GetValue(provider, static _ => new PinnedControl());
        await pinned.Gate.WaitAsync(cancellationToken);
        try
        {
            return pinned.Control ??= await ResolveUnpinnedAsync(provider, cancellationToken);
        }
        finally { pinned.Gate.Release(); }
    }

    // Neither OpenAI-compatible server exposes a dependable per-model list of
    // effort levels. Probe rendering without generation and advertise only
    // stable, observably distinct levels.
    internal async Task<IReadOnlyList<string>> ResolveReasoningEffortsAsync(
        ProviderConfig provider,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (provider.Type is not (ProviderTypes.Vllm or ProviderTypes.LlamaCpp or ProviderTypes.TensorFold)) return [];
        var key = (provider.Id, provider.Type, provider.BaseUrl, provider.Model, provider.ConfigurationJson);
        EffortCacheEntry entry;
        lock (cacheLock)
        {
            if (!effortCache.TryGetValue(key, out entry!))
            {
                if (effortCache.Count >= MaximumEntries)
                {
                    var oldest = effortCache.Where(pair => pair.Value.Users == 0)
                        .OrderBy(pair => pair.Value.Expires).FirstOrDefault();
                    if (oldest.Value is null) return [];
                    effortCache.Remove(oldest.Key);
                }
                entry = new EffortCacheEntry();
                effortCache.Add(key, entry);
            }
            entry.Users++;
        }
        try
        {
            await entry.Gate.WaitAsync(cancellationToken);
            try
            {
                if (entry.Expires > clock.GetUtcNow()) return entry.Efforts;
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(provider.RequestTimeout < ProbeTimeout ? provider.RequestTimeout : ProbeTimeout);
                IReadOnlyList<string> efforts;
                try { efforts = await DiscoverReasoningEffortsAsync(provider, timeout.Token); }
                catch (Exception exception) when (exception is HttpRequestException or JsonException or IOException
                    || exception is OperationCanceledException && !cancellationToken.IsCancellationRequested)
                { efforts = []; }
                cancellationToken.ThrowIfCancellationRequested();
                entry.Efforts = efforts;
                entry.Expires = clock.GetUtcNow().Add(efforts.Count == 0
                    ? TimeSpan.FromMinutes(1) : TimeSpan.FromMinutes(10));
                if (logger?.IsEnabled(LogLevel.Information) == true) logger.LogInformation(
                    "Reasoning-effort discovery for provider {ProviderId}, model {Model}: {Efforts}",
                    provider.Id, provider.Model, efforts.Count == 0 ? "none" : string.Join(',', efforts));
                return efforts;
            }
            finally { entry.Gate.Release(); }
        }
        finally
        {
            lock (cacheLock) entry.Users--;
        }
    }

    private async Task<IReadOnlyList<string>> DiscoverReasoningEffortsAsync(
        ProviderConfig provider,
        CancellationToken cancellationToken)
    {
        var off = ThinkingControl.ReasoningEffort("none", "effort-probe");
        var offFirst = await RenderAsync(provider, off, true, cancellationToken);
        if (offFirst is null) return [];
        var offSecond = await RenderAsync(provider, off, true, cancellationToken);
        if (offFirst != offSecond) return [];

        var result = new List<string>();
        var distinctRenders = new HashSet<string>(StringComparer.Ordinal) { offFirst };
        foreach (var effort in ReasoningEffortCandidates)
        {
            var control = ThinkingControl.ReasoningEffort(effort, "effort-probe");
            var first = await RenderAsync(provider, control, true, cancellationToken);
            if (first is null || first == offFirst) continue;
            var second = await RenderAsync(provider, control, true, cancellationToken);
            if (first == second && distinctRenders.Add(first)) result.Add(effort);
        }
        return result.Count == 0 ? [] : Array.AsReadOnly(["none", .. result]);
    }

    private async Task<ThinkingControl> ResolveUnpinnedAsync(ProviderConfig provider, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var configuration = JsonDocument.Parse(provider.ConfigurationJson);
        if (!ValidateConfiguration(configuration.RootElement, out var error)) throw new InvalidOperationException(error);
        if (configuration.RootElement.TryGetProperty("thinkingKeyword", out var keyword))
        {
            TryScalar(configuration.RootElement, "thinkingOnValue", out var on);
            TryScalar(configuration.RootElement, "thinkingOffValue", out var off);
            return new(keyword.GetString(), on, off,
                configuration.RootElement.TryGetProperty("thinkingTopLevel", out var top) && top.GetBoolean(), "configured");
        }
        if (provider.Type is not (ProviderTypes.Vllm or ProviderTypes.LlamaCpp or ProviderTypes.TensorFold)) return ThinkingControl.Unknown;
        var key = (provider.Id, provider.Type, provider.BaseUrl, provider.Model, provider.ConfigurationJson);
        CacheEntry entry;
        lock (cacheLock)
        {
            if (!cache.TryGetValue(key, out entry!))
            {
                if (cache.Count >= MaximumEntries)
                {
                    var oldest = cache.Where(pair => pair.Value.Users == 0).OrderBy(pair => pair.Value.Expires).FirstOrDefault();
                    if (oldest.Value is null) return ThinkingControl.Unknown;
                    cache.Remove(oldest.Key);
                }
                entry = new CacheEntry();
                cache.Add(key, entry);
            }
            entry.Users++;
        }
        try
        {
            await entry.Gate.WaitAsync(cancellationToken);
            try
            {
                if (entry.Expires > clock.GetUtcNow()) return entry.Control;
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(provider.RequestTimeout < ProbeTimeout ? provider.RequestTimeout : ProbeTimeout);
                ThinkingControl result;
                try { result = await DiscoverAsync(provider, timeout.Token); }
                catch (Exception exception) when (exception is HttpRequestException or JsonException or IOException
                    || exception is OperationCanceledException && !cancellationToken.IsCancellationRequested)
                { result = ThinkingControl.Unknown; }
                cancellationToken.ThrowIfCancellationRequested();
                if (logger?.IsEnabled(LogLevel.Information) == true) logger.LogInformation("Thinking control discovery for provider {ProviderId}, model {Model}: {Keyword}, {Source}; unknown hidden requests use unverified legacy control",
                    provider.Id, provider.Model, result.Keyword ?? "unknown", result.Source);
                entry.Control = result;
                entry.Expires = clock.GetUtcNow().Add(result.Keyword is null ? TimeSpan.FromMinutes(1) : TimeSpan.FromMinutes(10));
                return result;
            }
            finally { entry.Gate.Release(); }
        }
        finally
        {
            lock (cacheLock) entry.Users--;
        }
    }

    private async Task<ThinkingControl> DiscoverAsync(ProviderConfig provider, CancellationToken cancellationToken)
    {
        var vllm = provider.Type == ProviderTypes.Vllm;
        using var metadata = provider.Type == ProviderTypes.TensorFold
            ? null : await SendAsync(provider, vllm ? "tokenizer_info" : "props", null, cancellationToken);
        var template = metadata is null ? null : FindTemplate(metadata.RootElement);
        // Metadata prioritizes candidates; server normalization can support a control absent from the raw template.
        bool Mentions(string name) => template is not null
            && Regex.IsMatch(template, $"\\b{name}\\b", RegexOptions.CultureInvariant);
        var booleanCandidates = new[] { "enable_thinking", "thinking", "enable_reasoning" }
            .Where(name => name != "enable_reasoning" || Mentions(name))
            .OrderByDescending(Mentions);
        foreach (var name in booleanCandidates)
        {
            var candidate = ThinkingControl.Boolean(name, "template-probe");
            if (await HasStableDifferenceAsync(provider, candidate, cancellationToken)) return candidate;
        }
        if (template is not null && template.Contains("none", StringComparison.Ordinal))
        {
            foreach (var name in new[] { "reasoning_effort", "reasoning_strength" })
            {
                if (!Regex.IsMatch(template, $"\\b{name}\\b", RegexOptions.CultureInvariant)) continue;
                foreach (var effort in new[] { "medium", "high" })
                {
                    var candidate = new ThinkingControl(name, JsonSerializer.SerializeToElement(effort),
                        JsonSerializer.SerializeToElement("none"), Source: "template-probe");
                    if (await HasStableDifferenceAsync(provider, candidate, cancellationToken)) return candidate;
                }
            }
        }
        // Prefer normal effort; only request high when medium cannot establish an on/off control.
        // Some servers normalize this top-level control before rendering the template.
        foreach (var effort in new[] { "medium", "high" })
        {
            var candidate = new ThinkingControl("reasoning_effort", JsonSerializer.SerializeToElement(effort),
                JsonSerializer.SerializeToElement("none"), IsTopLevel: true, Source: "template-probe");
            if (await HasStableDifferenceAsync(provider, candidate, cancellationToken)) return candidate;
        }
        return ThinkingControl.Unknown;
    }

    private async Task<bool> HasStableDifferenceAsync(ProviderConfig provider, ThinkingControl candidate,
        CancellationToken cancellationToken)
    {
        var on = await RenderAsync(provider, candidate, true, cancellationToken);
        if (on is null) return false;
        var off = await RenderAsync(provider, candidate, false, cancellationToken);
        return off is not null && on != off
            && on == await RenderAsync(provider, candidate, true, cancellationToken)
            && off == await RenderAsync(provider, candidate, false, cancellationToken);
    }

    private static string? FindTemplate(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) return null;
        if (root.TryGetProperty("chat_template", out var template) && ConfigurationJson.TryReadString(template, out var text))
            return text;
        return root.TryGetProperty("tokenizer_config", out var config) ? FindTemplate(config) : null;
    }

    private async Task<string?> RenderAsync(ProviderConfig provider, ThinkingControl control, bool enabled,
        CancellationToken cancellationToken)
    {
        var payload = new Dictionary<string, object?>
        {
            ["model"] = provider.Model,
            ["messages"] = new[] { new { role = "user", content = "Reply briefly." } },
            ["add_generation_prompt"] = true,
            ["add_special_tokens"] = false
        };
        control.Apply(payload, enabled);
        if (provider.Type == ProviderTypes.TensorFold) payload["return_tokens"] = true;
        using var response = await SendAsync(provider, provider.Type == ProviderTypes.TensorFold
            ? "v1/tokenize" : provider.Type == ProviderTypes.Vllm ? "tokenize" : "apply-template",
            payload, cancellationToken);
        if (response is null || response.RootElement.ValueKind != JsonValueKind.Object) return null;
        if (provider.Type is ProviderTypes.Vllm or ProviderTypes.TensorFold)
        {
            if (!response.RootElement.TryGetProperty("tokens", out var tokens) || tokens.ValueKind != JsonValueKind.Array
                || tokens.GetArrayLength() == 0 || tokens.EnumerateArray().Any(token => token.ValueKind != JsonValueKind.Number || !token.TryGetInt64(out var id) || id < 0)) return null;
            return string.Join(',', tokens.EnumerateArray().Select(token => token.GetInt64()));
        }
        return response.RootElement.TryGetProperty("prompt", out var prompt)
            && ConfigurationJson.TryReadString(prompt, out var rendered)
            && !string.IsNullOrWhiteSpace(rendered) ? rendered : null;
    }

    private async Task<JsonDocument?> SendAsync(ProviderConfig provider, string endpoint, object? payload,
        CancellationToken cancellationToken)
    {
        try { return await SendCoreAsync(provider, endpoint, payload, cancellationToken); }
        catch (Exception exception) when (exception is HttpRequestException or JsonException or IOException)
        { return null; }
    }

    private async Task<JsonDocument?> SendCoreAsync(ProviderConfig provider, string endpoint, object? payload,
        CancellationToken cancellationToken)
    {
        using var client = httpClientFactory.CreateClient(OpenAiCompatibleContextService.HttpClientName);
        // These small probes contain only the validated model identity and scalar controls.
        // Use the same length-known JSON transport as counting: TensorFold's bounded
        // tokenizer deliberately requires Content-Length and does not accept chunked bodies.
        using var request = payload is null
            ? new HttpRequestMessage(HttpMethod.Get, new Uri(provider.RequireBaseUrl(), endpoint))
            : OpenAiCompatibleRequestBuilder.JsonPost(provider, endpoint,
                JsonSerializer.SerializeToUtf8Bytes(payload));
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (!response.IsSuccessStatusCode) return null;
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        await using var bounded = new BoundedReadStream(stream, OpenAiCompatibleContextService.MaxMetadataResponseBytes,
            static () => new IOException("Thinking capability response exceeded its byte limit."));
        return await JsonDocument.ParseAsync(bounded, new JsonDocumentOptions
        {
            AllowDuplicateProperties = false,
            AllowTrailingCommas = false,
            CommentHandling = JsonCommentHandling.Disallow,
            MaxDepth = 32
        }, cancellationToken);
    }
}
