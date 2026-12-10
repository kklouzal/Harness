using System.Collections.Frozen;
using System.Security.Cryptography;
using System.Text;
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

// This is a contract for the effective template, never a model-name classifier.
// Selection controls are fixed wire values; Toggle retains the independent
// boolean contract needed by maintenance requests.
internal sealed record ProviderThinkingProfile(
    ThinkingControl Toggle,
    IReadOnlyDictionary<string, ThinkingControl> Selections,
    string Source,
    string? TemplateSha256 = null,
    string? SourceUri = null,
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
    bool? SupportsExactChatCounting = null,
    bool RequiresNativeHarmonyReplay = false,
    VllmPromptPreparation PromptPreparation = VllmPromptPreparation.Unqualified)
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

    internal ThinkingControl Select(string selection) =>
        Selections.TryGetValue(CanonicalSelection(selection), out var control) ? control
            : throw new ProviderUnavailableException("The selected thinking mode is not supported by the effective provider model.");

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

internal static class ProviderThinkingProfiles
{
    private sealed record Definition(string Hash, string? ToggleKeyword,
        string[] Efforts, string SourceUri, ProviderReasoningReplayPolicy ReplayPolicy,
        bool ReasoningWithTools);

    // Templates whose fingerprint selects behavior beyond the definition below.
    private const string GptOssTemplateSha256 = "a4c9919cbbd4acdd51ccffe22da049264b1b73e59055fa58811a99efbd7c8146";
    private const string Qwen38FlashNextTemplateSha256 = "c3cf9e34abf4f9e36c2d72165aa9c132d3e2a725b6c2586aaa3a8af9d7a81041";

    // Hashes are SHA-256 of exact UTF-8 template text, including its whitespace.
    // Sources are pinned official model releases. Arbitrary effort interpolation
    // (notably gpt-oss) cannot extend the model's documented effort contract.
    private static readonly FrozenDictionary<string, Definition> Definitions = new[]
    {
        new Definition("a55ee1b1660128b7098723e0abcd92caa0788061051c62d51cbe87d9cf1974d8",
            "enable_thinking", [],
            "https://huggingface.co/Qwen/Qwen3-8B/resolve/b968826d9c46dd6066d109eabc6255188de91218/tokenizer_config.json",
            ProviderReasoningReplayPolicy.CurrentUserTurn, true),
        new Definition("a4aee8afcf2e0711942cf848899be66016f8d14a889ff9ede07bca099c28f715",
            "enable_thinking", [],
            "https://huggingface.co/Qwen/Qwen3.5-4B/resolve/851bf6e806efd8d0a36b00ddf55e13ccb7b8cd0a/chat_template.jinja",
            ProviderReasoningReplayPolicy.CurrentUserTurn, true),
        new Definition(Qwen38FlashNextTemplateSha256,
            "enable_thinking", ["low", "medium", "xhigh"],
            "https://huggingface.co/Qwen/Qwen3.8-Flash-Next/resolve/de4b8e4d43b917e7706784d8bb445c9af86a3540/chat_template.jinja",
            ProviderReasoningReplayPolicy.Preserve, true),
        new Definition(GptOssTemplateSha256,
            null, ["low", "medium", "high"],
            "https://huggingface.co/openai/gpt-oss-20b/resolve/6cee5e81ee83917806bbde320786a8fb61efebee/README.md",
            ProviderReasoningReplayPolicy.ToolTurns, true),
        new Definition("0a2c8073c878ab1da004bee933a998606537bbb62016310352c7285c3f01c5b5",
            "enable_thinking", [],
            "https://huggingface.co/google/gemma-4-E2B-it/resolve/3e22461f65e89153144f8adb70e3b8c2cc9845a7/chat_template.jinja",
            ProviderReasoningReplayPolicy.ToolTurns, true),
        new Definition("ae53464bf3be25802b3a5b37def7fd89667067d7577049b3b2d74c4d8de4c6d4",
            "enable_thinking", [],
            "https://huggingface.co/google/gemma-4-26B-A4B-it/resolve/4d7ae4984b7db7de8f8457170b3f1a419ee76d52/chat_template.jinja",
            ProviderReasoningReplayPolicy.CurrentUserTurn, true),
        // GB10's template since 2026-11-19: Google's above with the thinking-off empty thought channel also prompted after
        // tool results (and replayed in the current turn), and OpenAI-form text before its calls. Same thinking contract.
        new Definition("c59098e2887e6739a3a64aa74fd2dd5e2e98ab3fbf27937a34e0421f2f4fed33",
            "enable_thinking", [],
            "https://github.com/kklouzal/TensorFold/blob/6fde81066fbc216f6876cf77fed6078f4d7670f8/deploy/gb10/gemma4-chat-template-harness-20261119.jinja",
            ProviderReasoningReplayPolicy.CurrentUserTurn, true),
        // The same with T4: thinking on opens the thought channel after a user turn (long multi-turn conversations
        // otherwise produced an unnamed, unclosed channel). Same thinking contract.
        new Definition("c9bfe97c9d9e90beef33adfeaea4b38ec7e6b0410c3427cca6f82874fe950539",
            "enable_thinking", [],
            "https://github.com/kklouzal/TensorFold/blob/d393266eed97d67c47d9d98967279f63597ea9d8/deploy/gb10/gemma4-chat-template-harness-20261119-t4.jinja",
            ProviderReasoningReplayPolicy.CurrentUserTurn, true),
        // The same with T5: returned reasoning renders as the model generated it ('<|channel>thought\n' + reasoning +
        // '<channel|>', without the newline the earlier files add before the close), so a tool step replayed with its
        // reasoning re-renders token for token. Renders without returned reasoning are unchanged. Same thinking contract.
        new Definition("6e40d0624f96f98cb45c18322ff0c352a4f11d8457d38a50e098e8a8ecf723c1",
            "enable_thinking", [],
            "https://github.com/kklouzal/TensorFold/blob/22061d6a05c49bff4c86787beb2747f3da7cb503/deploy/gb10/gemma4-chat-template-harness-20261208-t4.jinja",
            ProviderReasoningReplayPolicy.CurrentUserTurn, true),
        new Definition("45690185067ea25c073bff2d3e425a45ee2564d2bbf6cdf7d885e139d460b8e0",
            "thinking", [],
            "https://huggingface.co/deepseek-ai/DeepSeek-V3.1/resolve/c0781d039fb7a1ba2abc4add0bdc293e92d2b8db/tokenizer_config.json",
            ProviderReasoningReplayPolicy.CurrentUserTurn, false)
    }.ToFrozenDictionary(definition => definition.Hash, StringComparer.Ordinal);

    internal static ProviderThinkingProfile FromTemplate(string template) =>
        FromTemplateFingerprint(Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(template))));

    internal static ProviderThinkingProfile FromTemplateFingerprint(string hash)
    {
        if (!Definitions.TryGetValue(hash, out var definition)) return ProviderThinkingProfile.Unknown;
        var source = "pinned-template:" + definition.Hash;
        var toggle = definition.ToggleKeyword is null ? ThinkingControl.Unknown
            : ThinkingControl.Boolean(definition.ToggleKeyword, source);
        return Create(toggle, definition.Efforts, source) with
        {
            TemplateSha256 = definition.Hash,
            SourceUri = definition.SourceUri,
            ReasoningReplayField = "reasoning_content",
            ReplayPolicy = definition.ReplayPolicy,
            SupportsReasoningWithTools = definition.ReasoningWithTools,
            SupportsTools = true,
            RequiresNativeHarmonyReplay = definition.Hash == GptOssTemplateSha256
        };
    }

    internal static ProviderThinkingProfile Configured(ThinkingControl control,
        ProviderThinkingProfile? modelProfile = null)
    {
        var original = modelProfile ?? ProviderThinkingProfile.Unknown;
        if (original.TemplateSha256 is not null)
        {
            if (original.Toggle.Keyword is null && control.OffValue is not null)
                throw new ProviderProtocolException("The pinned model has no supported off mode for this thinking override.");
            if (control.Keyword == original.Toggle.Keyword && control.IsTopLevel == original.Toggle.IsTopLevel)
            {
                if (control.OnValue is not { } configuredOn || original.Toggle.OnValue is not { } provenOn
                    || !JsonElement.DeepEquals(configuredOn, provenOn)
                    || control.OffValue is not { } configuredOff || original.Toggle.OffValue is not { } provenOff
                    || !JsonElement.DeepEquals(configuredOff, provenOff))
                    throw new ProviderProtocolException("Thinking override values disagree with the pinned model's proved on/off control.");
            }
            else if (control.Keyword == "reasoning_effort" && control.IsTopLevel)
            {
                if (control.OnValue is not { ValueKind: JsonValueKind.String } enabled
                    || !original.Selections.ContainsKey(original.CanonicalSelection(enabled.GetString()!))
                    || original.CanonicalSelection(enabled.GetString()!) is "on" or "off"
                    || control.OffValue is not { ValueKind: JsonValueKind.String } disabled
                    || disabled.GetString() != "none" || original.Toggle.OffValue is null)
                    throw new ProviderProtocolException("Thinking override values must respect the pinned model's canonical effort and off contracts.");
            }
            else throw new ProviderProtocolException("The thinking override has no proved keyword and placement alias for the pinned model.");
        }
        var modelActivation = Activation(original.Toggle);
        if (control.IsTopLevel && control.Keyword == "reasoning_effort")
            control = control with { OnControl = modelActivation };
        var configured = Create(control, original.SupportedSelections.Where(key => key is not ("on" or "off")).ToArray(),
            "configured", modelActivation);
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
        var template = FindTemplate(root);
        var profile = template is null ? ProviderThinkingProfile.Unknown : FromTemplate(template);
        if (providerType == ProviderTypes.TensorFold)
        {
            // The owned bridge fingerprints native preparation; stock TensorFold
            // has no tokenizer metadata endpoint. Its envelope is checked by the
            // discovery transport before reaching this method.
            if (root.TryGetProperty("chat_template_sha256", out var fingerprint)
                && ConfigurationJson.TryReadString(fingerprint, out var hash))
                profile = FromTemplateFingerprint(hash);
            if (root.TryGetProperty("capabilities", out var capabilities)
                && capabilities.ValueKind == JsonValueKind.Object)
            {
                var hasControl = capabilities.TryGetProperty("thinking_control", out var control)
                    && control.ValueKind != JsonValueKind.Null;
                var toggle = hasControl ? ReadControl(control) : profile.Toggle;
                var removesControl = hasControl && control.ValueKind == JsonValueKind.Object
                    && control.TryGetProperty("supported", out var supported) && supported.ValueKind == JsonValueKind.False;
                if (hasControl && !removesControl && profile.TemplateSha256 is not null
                    && (toggle.Keyword is null || toggle.Keyword != profile.Toggle.Keyword || toggle.IsTopLevel != profile.Toggle.IsTopLevel
                        || toggle.OnValue is not { } nativeOn || profile.Toggle.OnValue is not { } provenOn
                        || !JsonElement.DeepEquals(nativeOn, provenOn)
                        || toggle.OffValue is not { } nativeOff || profile.Toggle.OffValue is not { } provenOff
                        || !JsonElement.DeepEquals(nativeOff, provenOff)))
                    throw new ProviderProtocolException("Native thinking control metadata contradicts the pinned model's proved control contract.");
                var efforts = capabilities.TryGetProperty("reasoning_efforts", out var declared)
                    ? ReadEfforts(declared) : null;
                if (hasControl || efforts is not null || toggle.Keyword is not null)
                {
                    // A pinned model contract limits a native enum; server aliases
                    // do not authorize new model tiers. Native-only profiles keep
                    // their explicitly declared canonical vocabulary.
                    if (profile.TemplateSha256 is not null && efforts is not null)
                        efforts = efforts.Where(profile.Selections.ContainsKey).ToArray();
                    var native = Create(toggle, efforts ?? profile.Selections.Keys
                        .Where(key => key is not ("on" or "off")).ToArray(), "native-metadata");
                    profile = profile with
                    {
                        Toggle = native.Toggle,
                        Selections = native.Selections,
                        ReasoningEffortAliases = native.ReasoningEffortAliases,
                        Source = "native-metadata"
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
            // TensorFold 0.6.1's explicit coerce_effort contract maps these
            // previously advertised aliases to Qwen3.8's canonical tiers. They
            // remain accepted for persisted requests but are not menu choices.
            if (profile.TemplateSha256 == Qwen38FlashNextTemplateSha256)
                profile = profile with
                {
                    ReasoningEffortAliases = new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["none"] = "off",
                        ["minimal"] = "low",
                        ["high"] = "xhigh",
                        ["max"] = "xhigh"
                    }.ToFrozenDictionary(StringComparer.Ordinal)
                };
        }
        if (root.TryGetProperty("chat_template_caps", out var caps) && caps.ValueKind == JsonValueKind.Object)
            profile = profile with
            {
                SupportsTools = ReadBoolean(caps, "supports_tools"),
                SupportsParallelToolCalls = ReadBoolean(caps, "supports_parallel_tool_calls")
            };
        if (providerType == ProviderTypes.Vllm)
        {
            if (root.TryGetProperty("capabilities", out var inputCapabilities) && inputCapabilities.ValueKind == JsonValueKind.Object)
                profile = profile with { SupportsAudio = ReadBoolean(inputCapabilities, "audio") };
            // Chat Completions normalizes the deprecated reasoning_content
            // input alias; /tokenize does not. chat_utils consumes reasoning and
            // supplies both aliases to HF templates. One wire field works for
            // both paths (vLLM 0.31.0 chat_utils.py:2016,2040-2045).
            if (profile.ReasoningReplayField is not null)
                profile = profile with { ReasoningReplayField = "reasoning" };
            // Harmony generation builds its native preamble instead of using
            // the HF template used by /tokenize. The pinned GPT-OSS template
            // identifies this protocol; a family/model-name guess does not.
            if (profile.TemplateSha256 == GptOssTemplateSha256)
                profile = profile with { SupportsExactChatCounting = false };
        }
        return profile;
    }

    internal static ProviderThinkingProfile Create(ThinkingControl toggle,
        IReadOnlyList<string> efforts, string source, ThinkingControl? activation = null)
    {
        var choices = new Dictionary<string, ThinkingControl>(StringComparer.Ordinal);
        if (toggle.OffValue is { } off)
            choices.Add("off", toggle with { OnValue = off, OffValue = null, OnControl = null });
        if (efforts.Count == 0 && toggle.OnValue is not null)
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

    private static ProviderThinkingProfile ReadReplayFacts(ProviderThinkingProfile profile, JsonElement root)
    {
        if (root.TryGetProperty("reasoning_replay_field", out var field) && ConfigurationJson.TryReadString(field, out var replayField)
            && replayField is "reasoning_content" or "reasoning")
            profile = profile with { ReasoningReplayField = replayField };
        // A pinned template's replay policy is proved, and this boolean can't express all of them.
        if (profile.TemplateSha256 is null && ReadBoolean(root, "preserve_reasoning") is { } preserve)
            profile = profile with
            {
                ReplayPolicy = preserve ? ProviderReasoningReplayPolicy.Preserve
                : ProviderReasoningReplayPolicy.CurrentUserTurn
            };
        if (ReadBoolean(root, "reasoning_with_tools") is { } tools)
        {
            if (tools && profile.TemplateSha256 is not null && profile.SupportsReasoningWithTools == false)
                throw new ProviderProtocolException("Native reasoning-with-tools metadata contradicts the pinned model's documented limitation.");
            profile = profile with { SupportsReasoningWithTools = tools };
        }
        return profile;
    }

    private static bool IsScalar(JsonElement value) => value.ValueKind is JsonValueKind.True or JsonValueKind.False
        or JsonValueKind.Number or JsonValueKind.String
        && (value.ValueKind != JsonValueKind.String || ConfigurationJson.TryReadString(value, out var text) && text.Length <= 128);

    private static bool? ReadBoolean(JsonElement root, string key) =>
        root.TryGetProperty(key, out var value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? value.GetBoolean() : null;

    private static string? FindTemplate(JsonElement root)
    {
        if (root.TryGetProperty("chat_template", out var template)
            && ConfigurationJson.TryReadString(template, out var text)) return text;
        return root.TryGetProperty("tokenizer_config", out var config) && config.ValueKind == JsonValueKind.Object
            ? FindTemplate(config) : null;
    }
}
