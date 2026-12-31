using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;

// Rendering validates the effective wire control. Model support comes from the
// provider's advertised contract or a configured control, not the render's text.
internal sealed record ThinkingControl(string? Keyword, JsonElement? OnValue = null,
    JsonElement? OffValue = null, bool IsTopLevel = false, string Source = "unknown",
    ThinkingControl? OnControl = null)
{
    internal static readonly ThinkingControl Unknown = new((string?)null);
    internal static ThinkingControl Boolean(string keyword, string source) =>
        new(keyword, JsonSerializer.SerializeToElement(true), JsonSerializer.SerializeToElement(false), Source: source);
    internal static ThinkingControl ReasoningEffort(string effort, string source = "selected", ThinkingControl? onControl = null) =>
        new("reasoning_effort", JsonSerializer.SerializeToElement(effort), IsTopLevel: true, Source: source, OnControl: onControl);

    internal ThinkingControl ForRequest(bool? enabled)
    {
        if (enabled is null) return this;
        if (Keyword is null)
        {
            throw new ProviderUnavailableException("The effective provider model does not establish the requested thinking control.");
        }
        if ((enabled.Value ? OnValue : OffValue) is null)
            throw new ProviderUnavailableException("The effective provider model does not support the requested thinking mode.");
        return this;
    }

    internal void Apply(Dictionary<string, object?> payload, bool? enabled)
    {
        if (Keyword is null || enabled is null) return;
        var value = enabled.Value ? OnValue : OffValue;
        if (value is null) return;
        // Positive effort does not activate llama.cpp's template switch when
        // its server default is off. Carry the independently proved on control;
        // do not infer a generic enable_thinking keyword from the level name.
        if (enabled.Value && OnControl?.Keyword is { } onKeyword && OnControl.OnValue is { } onValue)
        {
            if (OnControl.IsTopLevel) payload[onKeyword] = onValue;
            else TemplateArguments(payload)[onKeyword] = onValue;
        }
        if (IsTopLevel) payload[Keyword] = value.Value;
        else TemplateArguments(payload)[Keyword] = value.Value;
    }

    // vLLM TokenizeChatRequest has no top-level reasoning_effort. Match
    // ChatCompletionRequest.build_chat_params, including explicit-kwarg
    // precedence. This does not add a generic switch for DeepSeek's "thinking".
    internal static void ApplyForPrompt(string providerType, Dictionary<string, object?> payload,
        ThinkingControl? control, bool? enabled)
    {
        control?.Apply(payload, enabled);
        NormalizeVllmEffort(providerType, payload, prompt: true);
    }

    internal static void ApplyForGeneration(string providerType, Dictionary<string, object?> payload,
        ThinkingControl? control, bool? enabled)
    {
        control?.Apply(payload, enabled);
        NormalizeVllmEffort(providerType, payload, prompt: false);
    }

    private static void NormalizeVllmEffort(string providerType, Dictionary<string, object?> payload, bool prompt)
    {
        if (providerType != ProviderTypes.Vllm || !payload.TryGetValue("reasoning_effort", out var value)) return;
        if (value is not JsonElement { ValueKind: JsonValueKind.String } effort)
            throw new InvalidOperationException("Reasoning effort must be a JSON string.");
        if (prompt) payload.Remove("reasoning_effort");
        var kwargs = TemplateArguments(payload);
        kwargs["reasoning_effort"] = effort;
        if (!kwargs.ContainsKey("enable_thinking"))
            kwargs["enable_thinking"] = JsonSerializer.SerializeToElement(effort.GetString() != "none");
    }

    internal static Dictionary<string, object?> TemplateArguments(Dictionary<string, object?> payload)
    {
        if (!payload.TryGetValue("chat_template_kwargs", out var existing))
            payload["chat_template_kwargs"] = existing = new Dictionary<string, object?>();
        return existing as Dictionary<string, object?>
            ?? throw new InvalidOperationException("Thinking controls require dictionary template arguments.");
    }
}

internal sealed class ThinkingControlDiscovery(IHttpClientFactory httpClientFactory,
    ILogger<ThinkingControlDiscovery>? logger = null, TimeProvider? timeProvider = null)
{
    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;
    // Identity pins the complete profile for one immutable provider snapshot.
    private readonly ConditionalWeakTable<ProviderConfig, PinnedProfile> snapshots = new();
    private sealed class PinnedProfile
    {
        internal readonly SemaphoreSlim Gate = new(1, 1);
        internal ProviderThinkingProfile? Profile;
    }
    private readonly object cacheLock = new();
    private readonly Dictionary<(Guid Id, string Type, Uri? Url, string Model, string Config), CacheEntry> cache = new();
    private sealed class CacheEntry
    {
        internal readonly SemaphoreSlim Gate = new(1, 1);
        internal bool Initialized;
        // The cached profile came from a provider answer, not a transport failure.
        internal volatile bool Answered;
        // There is no answer because the provider took too long, and the longest time that was waited so.
        internal bool TimedOut;
        internal TimeSpan Waited;
        internal long Timestamp;
        internal TimeSpan Lifetime;
        internal ProviderThinkingProfile Profile = ProviderThinkingProfile.Unknown;
        internal int Users;
    }
    private const int MaximumEntries = 256;
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(4);
    // What a run waits for a provider that has not answered once, as a busy one after a restart of Harness. Without the answer
    // the run would leave out what the template keeps, above all earlier reasoning, and the provider would read the conversation
    // again, for this run and once more when it has answered. A provider that says nothing in that time gets it only once.
    private static readonly TimeSpan RunProbeTimeout = TimeSpan.FromMinutes(1);

    internal static bool ValidateConfiguration(JsonElement configuration, out string? error)
    {
        error = null;
        if (configuration.ValueKind != JsonValueKind.Object)
        {
            error = "Provider configuration must be an object.";
            return false;
        }
        if (configuration.TryGetProperty("vllmRenderer", out var renderer)
            && (!ConfigurationJson.TryReadString(renderer, out var mode)
                || !string.IsNullOrWhiteSpace(mode) && mode is not ("hf" or "kimi_k3")))
        {
            error = "vllmRenderer must be hf, kimi_k3, or blank to leave prompt preparation unqualified.";
            return false;
        }
        var keys = new[] { "thinkingKeyword", "thinkingOnValue", "thinkingOffValue", "thinkingTopLevel" };
        var present = keys.Count(key => configuration.TryGetProperty(key, out _));
        if (present == 0 || present == 1 && configuration.TryGetProperty("thinkingTopLevel", out var alone)
            && alone.ValueKind == JsonValueKind.False) return true;
        if (!configuration.TryGetProperty("thinkingKeyword", out var keyword)
            || !ConfigurationJson.TryReadString(keyword, out var name)
            || !Regex.IsMatch(name, "^[A-Za-z_][A-Za-z0-9_]{0,63}\\z", RegexOptions.CultureInvariant)
            || !TryScalar(configuration, "thinkingOnValue", out var on)
            || !TryScalar(configuration, "thinkingOffValue", out var off)
            || JsonElement.DeepEquals(on, off))
        {
            error = "Thinking overrides require an identifier and distinct JSON scalar on/off values.";
            return false;
        }
        if (name is "messages" or "tools" or "documents" or "model"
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
        if (top.ValueKind == JsonValueKind.True && name != "reasoning_effort")
        {
            error = "Top-level mode overrides support reasoning_effort only. Token budgets bound reasoning but cannot enable a disabled thinking mode; select a separate token budget and use the native toggle.";
            return false;
        }
        if (top.ValueKind == JsonValueKind.True && !ValidTopLevelControl(name, on, off))
        {
            error = "Top-level reasoning_effort override values must be JSON strings.";
            return false;
        }
        return true;
    }

    internal static bool ValidTopLevelControl(string keyword, JsonElement on, JsonElement off) => keyword switch
    {
        "reasoning_effort" => on.ValueKind == JsonValueKind.String && off.ValueKind == JsonValueKind.String,
        _ => false
    };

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
            if (document.RootElement.ValueKind == JsonValueKind.String
                && !ConfigurationJson.TryReadString(document.RootElement, out _)) return false;
            value = document.RootElement.Clone();
            return true;
        }
        catch (JsonException) { return false; }
    }

    internal async Task<ThinkingControl> ResolveSelectionAsync(ProviderConfig provider,
        string? selected, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // The provider default is not an inferred "on" control and needs no probe.
        if (selected is null) return ThinkingControl.Unknown;
        return (await ResolveProfileAsync(provider, cancellationToken)).Select(selected);
    }

    internal async Task<ThinkingControl> ResolveAsync(ProviderConfig provider, CancellationToken cancellationToken) =>
        (await ResolveProfileAsync(provider, cancellationToken)).Toggle;

    internal async Task<IReadOnlyList<string>> ResolveReasoningEffortsAsync(
        ProviderConfig provider, CancellationToken cancellationToken) =>
        (await ResolveProfileAsync(provider, cancellationToken)).SupportedSelections;

    internal async Task<ProviderThinkingProfile> ResolveProfileAsync(ProviderConfig provider,
        CancellationToken cancellationToken, bool forRun = false)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var pinned = snapshots.GetValue(provider, static _ => new PinnedProfile());
        await pinned.Gate.WaitAsync(cancellationToken);
        try { return pinned.Profile ??= await ResolveUnpinnedAsync(provider, forRun, cancellationToken); }
        finally { pinned.Gate.Release(); }
    }

    private static (ThinkingControl? Control, VllmPromptPreparation Preparation) ReadConfiguration(ProviderConfig provider)
    {
        using var configuration = JsonDocument.Parse(provider.ConfigurationJson);
        if (!ValidateConfiguration(configuration.RootElement, out var error)) throw new ProviderProtocolException(error!);
        // This is an explicit operator declaration of the complete effective
        // renderer/parser preparation contract. Tokenizer/model names and a
        // template fingerprint cannot establish that server runtime policy.
        var preparation = provider.Type == ProviderTypes.Vllm
            && configuration.RootElement.TryGetProperty("vllmRenderer", out var renderer)
            ? renderer.GetString() switch
            {
                "hf" => VllmPromptPreparation.Hf,
                "kimi_k3" => VllmPromptPreparation.NativeK3,
                _ => VllmPromptPreparation.Unqualified
            } : VllmPromptPreparation.Unqualified;
        if (!configuration.RootElement.TryGetProperty("thinkingKeyword", out var keyword)) return (null, preparation);
        TryScalar(configuration.RootElement, "thinkingOnValue", out var on);
        TryScalar(configuration.RootElement, "thinkingOffValue", out var off);
        return (new(keyword.GetString(), on, off,
            configuration.RootElement.TryGetProperty("thinkingTopLevel", out var top) && top.GetBoolean(), "configured"), preparation);
    }

    private async Task<ProviderThinkingProfile> ResolveUnpinnedAsync(ProviderConfig provider, bool forRun,
        CancellationToken cancellationToken)
    {
        var (configured, preparation) = ReadConfiguration(provider);
        if (provider.Type is not (ProviderTypes.Vllm or ProviderTypes.LlamaCpp or ProviderTypes.TensorFold))
            return configured is null ? ProviderThinkingProfile.Unknown : ProviderThinkingProfiles.Configured(configured);
        ProviderThinkingProfile WithConfiguration(ProviderThinkingProfile profile)
        {
            if (configured is not null) profile = ProviderThinkingProfiles.Configured(configured, profile,
                keepOn: provider.Type == ProviderTypes.LlamaCpp);
            return profile with { PromptPreparation = preparation };
        }
        TimeSpan Limit(TimeSpan most) => provider.RequestTimeout < most ? provider.RequestTimeout : most;
        var key = (provider.Id, provider.Type, provider.BaseUrl, provider.Model, provider.ConfigurationJson);
        CacheEntry entry;
        lock (cacheLock)
        {
            if (!cache.TryGetValue(key, out entry!))
            {
                if (cache.Count >= MaximumEntries)
                {
                    var oldest = cache.Where(pair => pair.Value.Users == 0)
                        .OrderBy(pair => pair.Value.Initialized
                            ? pair.Value.Lifetime - clock.GetElapsedTime(pair.Value.Timestamp) : TimeSpan.MinValue)
                        .FirstOrDefault();
                    if (oldest.Value is null)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        throw new ProviderUnavailableException("Thinking profile discovery capacity is busy; retry after in-flight discovery completes.");
                    }
                    cache.Remove(oldest.Key);
                }
                entry = new CacheEntry();
                cache.Add(key, entry);
            }
            entry.Users++;
        }
        try
        {
            var limit = forRun && !entry.Answered && entry.Waited < Limit(RunProbeTimeout) ? Limit(RunProbeTimeout) : Limit(ProbeTimeout);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(limit);
            // Someone who waits longer may be asking already: this caller has the same answer then, or leaves without one.
            try { await entry.Gate.WaitAsync(timeout.Token); }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return entry.Answered ? entry.Profile : WithConfiguration(ProviderThinkingProfile.Unknown);
            }
            try
            {
                if (entry.Initialized && (!entry.TimedOut || entry.Waited >= limit)
                    && clock.GetElapsedTime(entry.Timestamp) < entry.Lifetime) return entry.Profile;
                ProviderThinkingProfile? discovered;
                Exception? down = null;
                var timedOut = false;
                try { discovered = await DiscoverAsync(provider, timeout.Token); }
                catch (Exception exception) when (exception is HttpRequestException or JsonException or IOException
                    || exception is OperationCanceledException && !cancellationToken.IsCancellationRequested)
                {
                    discovered = null;
                    timedOut = exception is OperationCanceledException;
                    // Only a provider that is down (ProviderTransientRetry.Classify: no connection, HTTP 5xx or 429) or
                    // that its configuration keeps from being asked is reported; any other refusal or a malformed answer
                    // keeps the degraded profile, as before.
                    if (DiscoveryUnavailable(exception) is not null) down = exception;
                }
                cancellationToken.ThrowIfCancellationRequested();
                if (discovered is null && entry.Initialized && entry.Answered)
                {
                    // Stale-while-revalidate: an unavailable refresh keeps this identity's
                    // last answered profile, so replay and effort policy (and the
                    // prompt prefix they shape) do not flip; retry after the short lifetime.
                    entry.Timestamp = clock.GetTimestamp();
                    entry.Lifetime = TimeSpan.FromMinutes(1);
                    if (logger?.IsEnabled(LogLevel.Warning) == true)
                        logger.LogWarning("Thinking profile refresh for provider {ProviderId}, model {Model} was unavailable; keeping the last answered profile",
                            provider.Id, provider.Model);
                    return entry.Profile;
                }
                // A provider that cannot be reached gave no answer at all. Caching "unknown" for it would leave work
                // started right after it comes back (a run resuming from an outage pause) with a degraded profile and
                // another prompt prefix; the caller sees the provider unavailable instead, and nothing is cached.
                if (down is not null)
                    throw DiscoveryUnavailable(down)!;
                var profile = WithConfiguration(discovered ?? ProviderThinkingProfile.Unknown);
                entry.Profile = profile;
                entry.Answered = discovered is not null;
                entry.TimedOut = timedOut;
                if (timedOut && entry.Waited < limit) entry.Waited = limit;
                entry.Timestamp = clock.GetTimestamp();
                // A configured override keeps its choices while the server gives no answer (it timed out, say); what the
                // server would have added (its levels, its media support) is asked for again as soon as any unknown result.
                entry.Lifetime = discovered is null || profile is { Selections.Count: 0, ReplayPolicy: ProviderReasoningReplayPolicy.Unknown }
                    ? TimeSpan.FromMinutes(1) : TimeSpan.FromMinutes(10);
                entry.Initialized = true;
                if (logger?.IsEnabled(LogLevel.Information) == true)
                    logger.LogInformation("Thinking profile for provider {ProviderId}, model {Model}: {Source}, {Selections}",
                        provider.Id, provider.Model, profile.Source, string.Join(',', profile.SupportedSelections));
                return profile;
            }
            finally { entry.Gate.Release(); }
        }
        finally { lock (cacheLock) entry.Users--; }
    }

    // The failure to report when nothing was learned, or null: a configuration fault (never an outage), a connection
    // failure (no status), or HTTP 5xx or 429 carried as a status-bearing diagnostic, so ProviderTransientRetry
    // classifies it like any other pre-turn request.
    private static ProviderContextUnavailableException? DiscoveryUnavailable(Exception exception) => exception switch
    {
        _ when ProviderHttp.ConfigurationFault(exception) is { } fault =>
            new ProviderContextUnavailableException($"Thinking-profile discovery failed: {fault}", exception),
        HttpRequestException { StatusCode: { } status } when (int)status is 429 or (>= 500 and <= 599) =>
            new ProviderContextDiagnosticException($"Thinking-profile discovery failed (HTTP {(int)status}).", exception)
            { StatusCode = status },
        HttpRequestException { StatusCode: null } when ProviderTransientRetry.IsUnreachable(exception) =>
            new ProviderContextUnavailableException("Thinking-profile discovery could not reach the provider.", exception),
        _ => null
    };

    // Transport failures propagate (the refresh is unavailable, not an answer);
    // a definitive rejection or invalid answer yields a reduced or unknown profile.
    private async Task<ProviderThinkingProfile> DiscoverAsync(ProviderConfig provider,
        CancellationToken cancellationToken)
    {
        using var metadata = provider.Type == ProviderTypes.TensorFold
            ? await SendAsync(provider, "v1/tokenize", MetadataPayload(provider), cancellationToken)
            : await SendAsync(provider, provider.Type == ProviderTypes.Vllm ? "tokenizer_info" : "props", null, cancellationToken);
        // vLLM serves its tokenizer's metadata only when it is started to, and renders prompts without it.
        if (metadata is null && provider.Type != ProviderTypes.Vllm || metadata is not null && provider.Type == ProviderTypes.TensorFold
            && !ValidTensorFoldEnvelope(provider, metadata.RootElement)) return ProviderThinkingProfile.Unknown;
        var profile = metadata is null ? ProviderThinkingProfile.Unknown
            : ProviderThinkingProfiles.FromMetadata(provider.Type, metadata.RootElement);
        (profile, var rendered) = await DiscoverReplayAsync(provider, profile, cancellationToken);
        profile = profile with { Date = await DiscoverDateAsync(provider, metadata?.RootElement, rendered, cancellationToken) };
        if (provider.Type == ProviderTypes.LlamaCpp && (profile.SupportsImages == true || profile.SupportsVideos == true)
            // A sleeping server answers /props but must load its model again to count; reading a catalog must not wake it.
            && !IsSleeping(metadata!.RootElement)
            && !await CountsChatInputAsync(provider, cancellationToken))
            profile = profile with { SupportsImages = false, SupportsVideos = false };
        // llama.cpp already rendered each level it lists, so only TensorFold's declarations need the render probes.
        if (profile.Selections.Count == 0 || provider.Type != ProviderTypes.TensorFold) return profile;

        var stable = new Dictionary<string, (ThinkingControl Control, string Render)>(StringComparer.Ordinal);
        foreach (var selection in profile.SupportedSelections)
        {
            var control = profile.Selections[selection];
            var first = await RenderAsync(provider, control, true, cancellationToken);
            if (first is null) continue;
            var second = await RenderAsync(provider, control, true, cancellationToken);
            if (first == second) stable.Add(selection, (control, first));
        }

        var toggle = ThinkingControl.Unknown;
        if (profile.Toggle.Keyword is not null)
        {
            var on = stable.TryGetValue("on", out var enabled) ? enabled.Render
                : await RenderAsync(provider, profile.Toggle, true, cancellationToken);
            var off = stable.TryGetValue("off", out var disabled) ? disabled.Render
                : await RenderAsync(provider, profile.Toggle, false, cancellationToken);
            if (on is not null && off is not null
                && (stable.ContainsKey("on") || on == await RenderAsync(provider, profile.Toggle, true, cancellationToken))
                && (stable.ContainsKey("off") || off == await RenderAsync(provider, profile.Toggle, false, cancellationToken)))
                toggle = profile.Toggle;
        }
        if (toggle.Keyword is null)
        {
            stable.Remove("on");
            stable.Remove("off");
        }
        // Stable acceptance validates transport preparation. Equal prompts do
        // not refute an authoritative generation control or collapse its tiers.
        return profile.WithValidatedSelections(stable.ToDictionary(pair => pair.Key,
            pair => pair.Value.Control, StringComparer.Ordinal), toggle);
    }

    // The two switches the templates in use have for the reasoning of earlier turns: Qwen's and Gemma's, and GLM's. A template
    // ignores the one it does not know, so one render tries both.
    private static readonly string[] ReplaySwitches = ["preserve_thinking", "clear_thinking"];
    private const string ReplayedStep = "KEPTSTEP";
    private const string ReplayedReply = "KEPTREPLY";

    // As in a run: some templates write other things, such as the date, without a system message or without tools.
    private static readonly HarnessMessage ProbeInstruction = HarnessMessage.Instruction("Help the user.");
    private static readonly object[] ProbeTools =
    [
        new
        {
            type = "function",
            function = new
            {
                name = "read_file",
                description = "Reads a file.",
                parameters = new { type = "object", properties = new { path = new { type = "string" } }, required = new[] { "path" } }
            }
        }
    ];

    // Whether a template renders the reasoning of an earlier turn, by itself or with its own switch: the server renders a short
    // conversation whose first turn has reasoning in it, and the rendered text shows it. Nothing is generated. llama.cpp states
    // it among its template's capabilities, and TensorFold states whether the template keeps it by itself. Also gives the text of
    // the conversation rendered without a switch, when that was asked for.
    private async Task<(ProviderThinkingProfile Profile, string? Rendered)> DiscoverReplayAsync(ProviderConfig provider, ProviderThinkingProfile profile,
        CancellationToken cancellationToken)
    {
        if (profile.ReplayPolicy == ProviderReasoningReplayPolicy.Preserve) return (profile, null);
        var field = provider.Type switch
        {
            // A server states the field only when its template treats requests with and without tools alike (DeepSeek V4 does
            // not); the render below, with tools as in a run, answers for the rest.
            ProviderTypes.TensorFold => profile.ReasoningReplayField ?? "reasoning_content",
            ProviderTypes.Vllm => "reasoning",
            _ => null
        };
        if (field is null) return (profile, null);
        string? plain = null;
        var kept = (Steps: false, Replies: false);
        if (profile.ReplayPolicy == ProviderReasoningReplayPolicy.Unknown)
        {
            // A server that renders no conversation at all does not with a switch either.
            if (await RenderedAsync(profile.KeepingReasoning(field)) is not { } byItself) return (profile, null);
            plain = byItself;
            kept = Kept(plain);
        }
        if (kept is { Steps: true, Replies: true }) return (profile.KeepingReasoning(field), plain);
        // The steps with tool calls are nearly all of a run's reasoning. Gemma 4's switch keeps those alone: its model card wants
        // the reasoning of other replies gone at the next user message.
        var switched = profile.KeepingReasoning(field, ReplaySwitches);
        if (await RenderedAsync(switched) is { } more && Kept(more) is { Steps: true } most && (most.Replies || !kept.Steps)) return (switched, plain);
        return (kept.Steps ? profile.KeepingReasoning(field) : profile, plain);

        // Which reasoning of the earlier turn is in the rendered text.
        static (bool Steps, bool Replies) Kept(string rendered) =>
            (rendered.Contains(ReplayedStep, StringComparison.Ordinal), rendered.Contains(ReplayedReply, StringComparison.Ordinal));

        Task<string?> RenderedAsync(ProviderThinkingProfile candidate)
        {
            var payload = ProbePayload(provider);
            payload["messages"] = OpenAiChatMessageTranslator.Translate(
            [
                ProbeInstruction,
                HarnessMessage.User("Look at the file."),
                HarnessMessage.Assistant(null, [new HarnessToolCall("call_1", "read_file", "{\"path\":\"notes.txt\"}")], ReplayedStep),
                HarnessMessage.ToolResult("call_1", "One line."),
                HarnessMessage.Assistant("It has one line.", [], ReplayedReply),
                HarnessMessage.User("Go on.")
            ], candidate, serverOwnsMarkup: provider.Type == ProviderTypes.TensorFold);
            payload["tools"] = ProbeTools;
            candidate.ApplyReplay(payload);
            return RenderTextAsync(provider, payload, cancellationToken);
        }
    }

    // The argument that sets the date a template writes, or null when it writes none or takes none. A prompt rendered already shows
    // whether the server's day is in it, and llama.cpp gives its template's source; only then is one more prompt rendered, with a day
    // in each argument that no clock shows. Nothing is generated.
    private async Task<PromptDate?> DiscoverDateAsync(ProviderConfig provider, JsonElement? metadata, string? rendered,
        CancellationToken cancellationToken)
    {
        if (provider.Type == ProviderTypes.LlamaCpp)
        {
            if (metadata is not { ValueKind: JsonValueKind.Object } props) return null;
            var named = PromptDate.Known.FirstOrDefault(date => new[] { "chat_template", "chat_template_tool_use" }.Any(key =>
                props.TryGetProperty(key, out var source) && ConfigurationJson.TryReadString(source, out var template) && date.IsNamedIn(template)));
            // Rendering would make a sleeping server load its model again; until it is awake its template's source answers.
            if (named is null || IsSleeping(props)) return named;
        }
        else
        {
            rendered ??= metadata is { ValueKind: JsonValueKind.Object } answer && answer.TryGetProperty("prompt", out var prompt)
                && ConfigurationJson.TryReadString(prompt, out var text) ? text : null;
            // The server's own time zone can be a day ahead or behind.
            var today = DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime);
            if (rendered is null || !Enumerable.Range(-1, 3).Any(days => PromptDate.Known.Any(date => date.IsWrittenIn(rendered, today.AddDays(days)))))
                return null;
        }
        var payload = ProbePayload(provider);
        payload["messages"] = OpenAiChatMessageTranslator.Translate([ProbeInstruction, HarnessMessage.User("Reply briefly.")]);
        payload["tools"] = ProbeTools;
        payload["chat_template_kwargs"] = PromptDate.Known.ToDictionary(date => date.Argument, date => date.Text(date.ProbeDay));
        try
        {
            return await RenderTextAsync(provider, payload, cancellationToken) is { } dated
                ? PromptDate.Known.FirstOrDefault(date => date.IsWrittenIn(dated, date.ProbeDay)) : null;
        }
        // llama.cpp reports a request its template refuses as HTTP 500; the server itself is up.
        catch (HttpRequestException exception) when (provider.Type == ProviderTypes.LlamaCpp
            && exception.StatusCode == System.Net.HttpStatusCode.InternalServerError)
        {
            return null;
        }
    }

    // The prompt the server's template makes of a request, or null when the server gives none.
    private async Task<string?> RenderTextAsync(ProviderConfig provider, Dictionary<string, object?> payload, CancellationToken cancellationToken)
    {
        payload.Remove("return_tokens");
        var (endpoint, answer) = ("apply-template", "prompt");
        if (provider.Type == ProviderTypes.TensorFold)
        {
            endpoint = "v1/tokenize";
            payload["return_prompt"] = true;
        }
        else if (provider.Type == ProviderTypes.Vllm)
        {
            (endpoint, answer) = ("tokenize", "token_strs");
            payload["return_token_strs"] = true;
        }
        using var response = await SendAsync(provider, endpoint, payload, cancellationToken);
        if (response is null || response.RootElement.ValueKind != JsonValueKind.Object
            || !response.RootElement.TryGetProperty(answer, out var prompt)) return null;
        return prompt.ValueKind == JsonValueKind.Array
            ? string.Concat(prompt.EnumerateArray().Select(token => ConfigurationJson.TryReadString(token, out var part) ? part : " "))
            : ConfigurationJson.TryReadString(prompt, out var text) ? text : null;
    }

    private static bool IsSleeping(JsonElement props) =>
        props.TryGetProperty("is_sleeping", out var sleeping) && sleeping.ValueKind == JsonValueKind.True;

    // Media is admitted only where it can be counted: a llama.cpp server older than its chat token counter
    // loads a vision model but cannot measure a prompt with an image in it. Only an answer decides: when none comes in
    // time, the server's own statement stands (and the levels read beside it), since a media prompt is counted before
    // it is generated anyway.
    private async Task<bool> CountsChatInputAsync(ProviderConfig provider, CancellationToken cancellationToken)
    {
        try
        {
            using var counted = await SendAsync(provider, OpenAiCompatibleContextService.LlamaChatCountEndpoint, new
            {
                model = provider.Model,
                messages = new[] { new { role = "user", content = "Reply briefly." } }
            }, cancellationToken);
            return counted is not null && OpenAiCompatibleContextService.TryReadInputTokens(counted.RootElement, out _);
        }
        catch (JsonException) { return false; }
        // llama.cpp reports a request its template refuses as HTTP 500; the server itself is up.
        catch (HttpRequestException exception) when (exception.StatusCode is { } status)
        {
            return (int)status is 429 or >= 502;
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or OperationCanceledException)
        {
            return true;
        }
    }

    private static Dictionary<string, object?> ProbePayload(ProviderConfig provider) => new()
    {
        ["model"] = provider.Model,
        ["messages"] = new[] { new { role = "user", content = "Reply briefly." } },
        ["add_generation_prompt"] = true,
        ["add_special_tokens"] = false,
        ["return_tokens"] = true
    };

    // TensorFold's metadata comes with a rendered prompt, whose text shows whether its template writes the date.
    private static Dictionary<string, object?> MetadataPayload(ProviderConfig provider)
    {
        var payload = ProbePayload(provider);
        payload["messages"] = OpenAiChatMessageTranslator.Translate([ProbeInstruction, HarnessMessage.User("Reply briefly.")]);
        payload["return_prompt"] = true;
        return payload;
    }

    // Only TensorFold's declared selections are probed, so only its tokenizer renders them.
    private async Task<string?> RenderAsync(ProviderConfig provider, ThinkingControl control, bool enabled,
        CancellationToken cancellationToken)
    {
        var payload = ProbePayload(provider);
        ThinkingControl.ApplyForPrompt(provider.Type, payload, control, enabled);
        using var response = await SendAsync(provider, "v1/tokenize", payload, cancellationToken);
        if (response is null || response.RootElement.ValueKind != JsonValueKind.Object
            || !response.RootElement.TryGetProperty("tokens", out var tokens) || tokens.ValueKind != JsonValueKind.Array
            || tokens.GetArrayLength() == 0 || tokens.EnumerateArray().Any(token => token.ValueKind != JsonValueKind.Number
                || !token.TryGetInt64(out var id) || id < 0)) return null;
        return string.Join(',', tokens.EnumerateArray().Select(token => token.GetInt64()));
    }

    private static bool ValidTensorFoldEnvelope(ProviderConfig provider, JsonElement root) =>
        root.ValueKind == JsonValueKind.Object
        && root.TryGetProperty("harness_tokenizer_version", out var revision) && revision.ValueKind == JsonValueKind.Number
        && revision.TryGetInt32(out var bridge) && bridge == 1
        && root.TryGetProperty("model", out var model) && ConfigurationJson.TryReadString(model, out var identity)
        && identity == provider.Model
        && root.TryGetProperty("context_length", out var context) && context.ValueKind == JsonValueKind.Number
        && context.TryGetInt32(out var maximum) && maximum > 0
        && root.TryGetProperty("count", out var count) && count.ValueKind == JsonValueKind.Number
        && count.TryGetInt32(out var tokens) && tokens >= 0;

    // Null is the provider's definitive rejection of this template request (an
    // answer). I/O, invalid JSON and other HTTP failures throw: discovery is then
    // unavailable rather than silently reduced to the probes that happened to succeed.
    private async Task<JsonDocument?> SendAsync(ProviderConfig provider, string endpoint, object? payload,
        CancellationToken cancellationToken)
    {
        using var client = httpClientFactory.CreateClient(OpenAiCompatibleContextService.HttpClientName);
        // Native TensorFold preparation requires Content-Length; retain the
        // same length-known, bounded JSON transport used by prompt counting.
        using var request = payload is null
            ? ProviderHttp.Request(provider, HttpMethod.Get, new Uri(provider.RequireBaseUrl(), endpoint))
            : OpenAiCompatibleRequestBuilder.JsonPost(provider, endpoint, JsonSerializer.SerializeToUtf8Bytes(payload));
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (!response.IsSuccessStatusCode)
            return OpenAiCompatibleContextService.IsDefinitiveTemplateRejection(response.StatusCode) ? null
                : throw new HttpRequestException($"Thinking capability request failed (HTTP {(int)response.StatusCode}).",
                    null, response.StatusCode);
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
