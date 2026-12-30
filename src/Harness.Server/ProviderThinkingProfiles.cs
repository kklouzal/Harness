using System.Collections.Frozen;
using System.Text.Json;

// Expert declaration of the complete renderer/parser preparation contract.
// Provider-wide qualification requires every selected model to share it; it
// never grants new model capabilities or qualified native K3 count controls.
internal enum VllmPromptPreparation
{
    Unqualified,
    Hf,
    NativeK3
}

// The provider's advertised contract or an operator's configured control, never a
// model-name or chat-template classifier: the template is the provider's concern.
// Selection controls are fixed wire values; Toggle retains the independent
// boolean contract needed by maintenance requests.
internal sealed record ProviderThinkingProfile(
    ThinkingControl Toggle,
    IReadOnlyDictionary<string, ThinkingControl> Selections,
    string Source,
    string? ReasoningReplayField = null,
    ProviderReasoningReplayPolicy ReplayPolicy = ProviderReasoningReplayPolicy.Unknown,
    bool? SupportsReasoningWithTools = null,
    bool? SupportsTools = null,
    bool? SupportsParallelToolCalls = null,
    IReadOnlyDictionary<string, string>? ReasoningEffortAliases = null,
    bool? SupportsStructuredOutput = null,
    bool? SupportsImages = null,
    bool? SupportsVideos = null,
    bool? SupportsAudio = null,
    VllmPromptPreparation PromptPreparation = VllmPromptPreparation.Unqualified,
    // Template arguments that make the template keep the reasoning of earlier turns, sent with every request. A template
    // that drops it at each new user message changes the prompt from that point on, and the provider reads it all again.
    IReadOnlyDictionary<string, JsonElement>? ReplayArguments = null,
    // The template writes the server's day at the start of the prompt unless this argument gives it another.
    PromptDate? Date = null)
{
    internal static readonly ProviderThinkingProfile Unknown = new(
        ThinkingControl.Unknown, FrozenDictionary<string, ThinkingControl>.Empty, "unknown");

    internal IReadOnlyList<string> SupportedSelections => Array.AsReadOnly(Selections.Keys
        .OrderBy(key => key switch
        {
            "off" => 0,
            "on" => 1,
            "minimal" => 2,
            "low" => 3,
            "medium" => 4,
            "high" => 5,
            "xhigh" => 6,
            "max" => 7,
            _ => throw new InvalidOperationException("Invalid canonical thinking selection.")
        }).ToArray());

    internal string CanonicalSelection(string selection) => ReasoningEffortAliases is not null
        && ReasoningEffortAliases.TryGetValue(selection, out var canonical) ? canonical : selection;

    internal IReadOnlyList<string> ToolChatSelections => SupportsReasoningWithTools != false
        ? SupportedSelections : Array.AsReadOnly(SupportedSelections.Where(key =>
        {
            var selected = Selections[key];
            return selected.Keyword == Toggle.Keyword && selected.IsTopLevel == Toggle.IsTopLevel
                && selected.OnValue is { } value && Toggle.OffValue is { } off && JsonElement.DeepEquals(value, off);
        }).ToArray());

    internal IReadOnlyDictionary<string, string>? ToolChatReasoningEffortAliases => ReasoningEffortAliases?
        .Where(pair => ToolChatSelections.Contains(pair.Value, StringComparer.Ordinal))
        .ToFrozenDictionary(StringComparer.Ordinal);

    // An unstated modality is left to the server's own validation, except where the adapter needs it advertised.
    internal static bool Admits(bool? advertised, bool mustBeAdvertised) =>
        mustBeAdvertised ? advertised == true : advertised != false;

    internal ThinkingControl Select(string selection) =>
        Selections.TryGetValue(CanonicalSelection(selection), out var control) ? control
            : throw new ProviderUnavailableException("The selected thinking mode is not supported by the effective provider model.");

    /// <summary>The template arguments of a request with these messages.</summary>
    internal void ApplyTemplate(Dictionary<string, object?> payload, IReadOnlyList<HarnessMessage> messages)
    {
        ApplyReplay(payload);
        // The day the context began, for as long as it lasts: a day that changes at the start of the prompt makes the provider read
        // all of it again. Only where a status in the prompt tells the model today's date.
        if (Date is { } date && messages is [{ ContextDay: { } day }, ..] && messages.Any(message => message.RuntimeStatusFrame))
            ThinkingControl.TemplateArguments(payload)[date.Argument] = date.Text(day);
    }

    internal void ApplyReplay(Dictionary<string, object?> payload)
    {
        if (ReplayArguments is null) return;
        var template = ThinkingControl.TemplateArguments(payload);
        foreach (var (name, value) in ReplayArguments) template[name] = value;
    }

    // The template keeps the reasoning of earlier turns that is sent in this field, given these arguments (none: by itself).
    internal ProviderThinkingProfile KeepingReasoning(string field, params ReadOnlySpan<string> arguments)
    {
        var switches = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var argument in arguments)
            // GLM's switch says what is cleared; the others say what is kept.
            switches[argument] = JsonSerializer.SerializeToElement(argument != "clear_thinking");
        return this with
        {
            ReasoningReplayField = field,
            ReplayPolicy = ProviderReasoningReplayPolicy.Preserve,
            ReplayArguments = switches.Count == 0 ? null : switches.ToFrozenDictionary(StringComparer.Ordinal)
        };
    }

    internal ProviderThinkingProfile WithValidatedSelections(
        IReadOnlyDictionary<string, ThinkingControl> selections, ThinkingControl toggle) =>
        this with
        {
            Selections = selections.ToFrozenDictionary(StringComparer.Ordinal),
            Toggle = toggle,
            ReasoningEffortAliases = ReasoningEffortAliases?.Where(pair => selections.ContainsKey(pair.Value))
                .ToFrozenDictionary(StringComparer.Ordinal)
        };
}

/// <summary>A chat template's argument for the date it writes, and the form it writes the server's day in without it.</summary>
/// <param name="ProbeYear">A year no clock shows, another one for each argument.</param>
internal sealed record PromptDate(string Argument, string Format, int ProbeYear)
{
    // Those of the official templates in use: Muse; Llama; LLM-jp. gpt-oss and others that write the date take none.
    internal static readonly IReadOnlyList<PromptDate> Known =
    [
        new("current_date", "yyyy-MM-dd", 2971),
        new("date_string", "dd MMM yyyy", 2972),
        new("conversation_start_date", "yyyy-MM-dd", 2973)
    ];

    internal string Text(DateOnly day) => day.ToString(Format, System.Globalization.CultureInfo.InvariantCulture);

    internal DateOnly ProbeDay => new(ProbeYear, 1, 2);

    internal bool IsWrittenIn(string rendered, DateOnly day) => Joined(rendered).Contains(Joined(Text(day)), StringComparison.Ordinal);

    /// <summary>Whether a template's source names the argument, as a variable of its own.</summary>
    internal bool IsNamedIn(string template) => System.Text.RegularExpressions.Regex.IsMatch(template,
        $@"(?<![\w.]){Argument}\b", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    // vLLM gives a prompt as its tokenizer's pieces, some of which mark a space with a character of their own (U+0120, U+2581).
    private static string Joined(string text) => string.Concat(text.Where(character => character is not (' ' or (char)0x120 or (char)0x2581)));
}

internal static class ProviderThinkingProfiles
{
    // keepOn: the configured "on" stays a choice beside the model's own efforts, because conversations, schedules and
    // channels may have it saved from before the server advertised any.
    internal static ProviderThinkingProfile Configured(ThinkingControl control,
        ProviderThinkingProfile? modelProfile = null, bool keepOn = false)
    {
        var original = modelProfile ?? ProviderThinkingProfile.Unknown;
        var modelActivation = Activation(original.Toggle);
        if (control.IsTopLevel && control.Keyword == "reasoning_effort")
            control = control with { OnControl = modelActivation };
        var configured = Create(control, original.SupportedSelections.Where(key => key is not ("on" or "off")).ToArray(),
            "configured", modelActivation, keepOn);
        var aliases = original.ReasoningEffortAliases?.Where(pair => configured.Selections.ContainsKey(pair.Value))
            .ToDictionary(StringComparer.Ordinal) ?? new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var pair in configured.ReasoningEffortAliases ?? FrozenDictionary<string, string>.Empty)
            aliases[pair.Key] = pair.Value;
        return original with
        {
            Toggle = configured.Toggle,
            Selections = configured.Selections,
            ReasoningEffortAliases = aliases.ToFrozenDictionary(StringComparer.Ordinal),
            Source = "configured"
        };
    }

    internal static ProviderThinkingProfile FromMetadata(string providerType, JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) return ProviderThinkingProfile.Unknown;
        var profile = ProviderThinkingProfile.Unknown;
        // Stock TensorFold has no tokenizer metadata endpoint; the owned bridge
        // advertises the loaded model's capabilities. Its envelope is checked by
        // the discovery transport before reaching this method.
        if (providerType == ProviderTypes.TensorFold
            && root.TryGetProperty("capabilities", out var capabilities)
            && capabilities.ValueKind == JsonValueKind.Object)
        {
            var hasControl = capabilities.TryGetProperty("thinking_control", out var control)
                && control.ValueKind != JsonValueKind.Null;
            var efforts = capabilities.TryGetProperty("reasoning_efforts", out var declared)
                ? ReadEfforts(declared) : null;
            if (hasControl || efforts is not null)
            {
                var native = Create(hasControl ? ReadControl(control) : ThinkingControl.Unknown,
                    efforts ?? [], "native-metadata");
                profile = native with
                {
                    ReasoningEffortAliases = capabilities.TryGetProperty("reasoning_effort_aliases", out var aliases)
                        && ReadAliases(aliases, native.Selections) is { } declaredAliases
                        ? (native.ReasoningEffortAliases ?? FrozenDictionary<string, string>.Empty)
                            .Where(pair => !declaredAliases.ContainsKey(pair.Key)).Concat(declaredAliases)
                            .ToFrozenDictionary(StringComparer.Ordinal)
                        : native.ReasoningEffortAliases
                };
            }
            profile = ReadReplayFacts(profile, capabilities);
            profile = profile with
            {
                SupportsStructuredOutput = ReadBoolean(capabilities, "structured_output"),
                SupportsImages = ReadBoolean(capabilities, "vision"),
                SupportsVideos = ReadBoolean(capabilities, "video"),
                SupportsAudio = ReadBoolean(capabilities, "audio")
            };
        }
        if (root.TryGetProperty("chat_template_caps", out var caps) && caps.ValueKind == JsonValueKind.Object)
        {
            if (providerType == ProviderTypes.LlamaCpp)
            {
                profile = ReadLlamaCppEfforts(caps);
                // The server knows its template's own switch and sets it for this one name.
                if (ReadBoolean(caps, "supports_preserve_reasoning") == true)
                    profile = profile.KeepingReasoning("reasoning_content", "preserve_reasoning");
            }
            profile = profile with
            {
                SupportsTools = ReadBoolean(caps, "supports_tools"),
                SupportsParallelToolCalls = ReadBoolean(caps, "supports_parallel_tool_calls")
            };
        }
        if (providerType == ProviderTypes.LlamaCpp
            && root.TryGetProperty("modalities", out var modalities) && modalities.ValueKind == JsonValueKind.Object)
            profile = profile with
            {
                SupportsImages = ReadBoolean(modalities, "vision"),
                SupportsVideos = ReadBoolean(modalities, "video")
            };
        if (providerType == ProviderTypes.Vllm
            && root.TryGetProperty("capabilities", out var inputCapabilities) && inputCapabilities.ValueKind == JsonValueKind.Object)
            profile = profile with { SupportsAudio = ReadBoolean(inputCapabilities, "audio") };
        return profile;
    }

    internal static ProviderThinkingProfile Create(ThinkingControl toggle,
        IReadOnlyList<string> efforts, string source, ThinkingControl? activation = null, bool keepOn = false)
    {
        var choices = new Dictionary<string, ThinkingControl>(StringComparer.Ordinal);
        if (toggle.OffValue is { } off)
            choices.Add("off", toggle with { OnValue = off, OffValue = null, OnControl = null });
        if ((keepOn || efforts.Count == 0) && toggle.OnValue is not null)
            choices.Add("on", toggle with { OffValue = null });
        foreach (var effort in efforts)
            choices.Add(effort, ThinkingControl.ReasoningEffort(effort, source, activation ?? Activation(toggle)));
        return new(toggle, choices.ToFrozenDictionary(StringComparer.Ordinal), source,
            ReasoningEffortAliases: choices.ContainsKey("off")
                ? new Dictionary<string, string>(StringComparer.Ordinal) { ["none"] = "off" }
                    .ToFrozenDictionary(StringComparer.Ordinal) : null);
    }

    private static ThinkingControl? Activation(ThinkingControl toggle) => !toggle.IsTopLevel
        && toggle.Keyword is "enable_thinking" or "thinking" or "enable_reasoning" ? toggle : null;

    private static ThinkingControl ReadControl(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object) return ThinkingControl.Unknown;
        if (value.TryGetProperty("supported", out var supported) && supported.ValueKind == JsonValueKind.False)
            return ThinkingControl.Unknown;
        if (!value.TryGetProperty("keyword", out var keyword) || !ConfigurationJson.TryReadString(keyword, out var name)
            || name is not ("enable_thinking" or "thinking" or "enable_reasoning" or "reasoning_effort")
            || !value.TryGetProperty("on_value", out var on) || !IsScalar(on)
            || !value.TryGetProperty("off_value", out var off) || !IsScalar(off)
            || JsonElement.DeepEquals(on, off)) return ThinkingControl.Unknown;
        var top = ReadBoolean(value, "top_level");
        if (top is null || top == true && !ThinkingControlDiscovery.ValidTopLevelControl(name, on, off))
            return ThinkingControl.Unknown;
        if (name == "reasoning_effort"
            && (on.ValueKind != JsonValueKind.String || off.ValueKind != JsonValueKind.String))
            return ThinkingControl.Unknown;
        return new(name, on.Clone(), off.Clone(), top.Value, "native-metadata");
    }

    // llama.cpp lists the levels its loaded template renders distinctly. "none" among them is the off choice;
    // without it the model has no advertised way to stop thinking, although the server accepts the value.
    private static ProviderThinkingProfile ReadLlamaCppEfforts(JsonElement caps)
    {
        if (!caps.TryGetProperty("reasoning_effort_levels", out var levels) || levels.ValueKind != JsonValueKind.Array)
            return ProviderThinkingProfile.Unknown;
        var tiers = levels.EnumerateArray().Where(level => !IsNone(level)).ToArray();
        var none = levels.GetArrayLength() - tiers.Length;
        if (none > 1 || levels.GetArrayLength() == 0 || ReadEfforts(JsonSerializer.SerializeToElement(tiers)) is not { } efforts)
            return ProviderThinkingProfile.Unknown;
        var toggle = none == 0 ? ThinkingControl.Unknown : new ThinkingControl("reasoning_effort",
            OffValue: JsonSerializer.SerializeToElement("none"), IsTopLevel: true, Source: "native-metadata");
        return Create(toggle, efforts, "native-metadata");

        static bool IsNone(JsonElement level) => level.ValueKind == JsonValueKind.String && level.ValueEquals("none");
    }

    private static string[]? ReadEfforts(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() > 6) return null;
        var values = new List<string>();
        foreach (var item in value.EnumerateArray())
        {
            if (!ConfigurationJson.TryReadString(item, out var effort)
                || effort is not ("minimal" or "low" or "medium" or "high" or "xhigh" or "max")
                || values.Contains(effort, StringComparer.Ordinal)) return null;
            values.Add(effort);
        }
        return values.ToArray();
    }

    // Earlier spellings the provider still accepts for its canonical selections
    // (for persisted requests); they are not menu choices. An inconsistent
    // declaration is ignored as a whole.
    private static Dictionary<string, string>? ReadAliases(JsonElement value,
        IReadOnlyDictionary<string, ThinkingControl> selections)
    {
        if (value.ValueKind != JsonValueKind.Object) return null;
        var aliases = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var alias in value.EnumerateObject())
        {
            if (alias.Name is not ("none" or "minimal" or "low" or "medium" or "high" or "xhigh" or "max")
                || selections.ContainsKey(alias.Name) || aliases.ContainsKey(alias.Name)
                || !ConfigurationJson.TryReadString(alias.Value, out var target) || !selections.ContainsKey(target))
                return null;
            aliases.Add(alias.Name, target);
        }
        return aliases;
    }

    private static ProviderThinkingProfile ReadReplayFacts(ProviderThinkingProfile profile, JsonElement root)
    {
        if (root.TryGetProperty("reasoning_replay_field", out var field) && ConfigurationJson.TryReadString(field, out var replayField)
            && replayField is "reasoning_content" or "reasoning")
            profile = profile with { ReasoningReplayField = replayField };
        if (ReadBoolean(root, "preserve_reasoning") is { } preserve)
            profile = profile with
            {
                ReplayPolicy = preserve ? ProviderReasoningReplayPolicy.Preserve
                : ProviderReasoningReplayPolicy.CurrentUserTurn
            };
        return profile with { SupportsReasoningWithTools = ReadBoolean(root, "reasoning_with_tools") };
    }

    private static bool IsScalar(JsonElement value) => value.ValueKind is JsonValueKind.True or JsonValueKind.False
        or JsonValueKind.Number or JsonValueKind.String
        && (value.ValueKind != JsonValueKind.String || ConfigurationJson.TryReadString(value, out var text) && text.Length <= 128);

    private static bool? ReadBoolean(JsonElement root, string key) =>
        root.TryGetProperty(key, out var value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? value.GetBoolean() : null;
}
