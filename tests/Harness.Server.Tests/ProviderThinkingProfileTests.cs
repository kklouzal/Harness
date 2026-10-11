using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

public sealed class ProviderThinkingProfileTests
{
    [Fact]
    public void VllmPreparationIsNotInferredFromTokenizerOrTemplate()
    {
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            chat_template = ProviderThinkingFixtures.Qwen3Template,
            tokenizer_class = "CachedKimiK3Tokenizer",
            vllmRenderer = "kimi_k3"
        }));
        var profile = ProviderThinkingProfiles.FromMetadata(ProviderTypes.Vllm, json.RootElement);
        Assert.Equal(VllmPromptPreparation.Unqualified, profile.PromptPreparation);
        Assert.Equal(VllmPromptPreparation.Unqualified, ProviderThinkingProfile.Unknown.PromptPreparation);
    }

    [Fact]
    public void PinnedGptOssTemplatePermitsOnlyDocumentedEfforts()
    {
        var profile = ProviderThinkingProfiles.FromTemplate(ProviderThinkingFixtures.GptOssTemplate);
        Assert.Equal(["low", "medium", "high"], profile.SupportedSelections);
        Assert.Null(profile.Toggle.Keyword);
        Assert.Throws<ProviderUnavailableException>(() => profile.Select("none"));
        Assert.Throws<ProviderUnavailableException>(() => profile.Select("minimal"));
        Assert.Throws<ProviderUnavailableException>(() => profile.Select("xhigh"));
        Assert.Throws<ProviderUnavailableException>(() => profile.Select("max"));
        Assert.Contains("/6cee5e81ee83917806bbde320786a8fb61efebee/", profile.SourceUri);
    }

    [Fact]
    public void ExactTemplateFingerprintIsRequiredAndNamesDoNotSelectProfiles()
    {
        var profile = ProviderThinkingProfiles.FromTemplate(ProviderThinkingFixtures.Qwen3Template);
        Assert.Equal(["off", "on"], profile.SupportedSelections);
        Assert.Empty(ProviderThinkingProfiles.FromTemplate(ProviderThinkingFixtures.Qwen3Template + "\n").SupportedSelections);
        using var json = JsonDocument.Parse("""{"model":"Qwen3.8-Flash-Next","chat_template":"{{ reasoning_effort }}"}""");
        Assert.Empty(ProviderThinkingProfiles.FromMetadata(ProviderTypes.Vllm, json.RootElement).SupportedSelections);
    }

    [Fact]
    public void FlashNextAliasesPreserveNativeSemanticsWithoutAdvertisingAliases()
    {
        using var json = JsonDocument.Parse("""
            {"chat_template_sha256":"c3cf9e34abf4f9e36c2d72165aa9c132d3e2a725b6c2586aaa3a8af9d7a81041"}
            """);
        var profile = ProviderThinkingProfiles.FromMetadata(ProviderTypes.TensorFold, json.RootElement);
        Assert.Equal(["off", "low", "medium", "xhigh"], profile.SupportedSelections);
        Assert.Equal("low", profile.CanonicalSelection("minimal"));
        Assert.Equal("xhigh", profile.CanonicalSelection("high"));
        Assert.Equal("xhigh", profile.CanonicalSelection("max"));
        Assert.Equal("off", profile.CanonicalSelection("none"));
        Assert.Equal("xhigh", profile.Select("high").OnValue!.Value.GetString());
        Assert.Equal(ProviderReasoningReplayPolicy.Preserve, profile.ReplayPolicy);
    }

    [Fact]
    public void VllmReplayUsesSharedParserInputAndHarmonyCountingIsUnavailable()
    {
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(new { chat_template = ProviderThinkingFixtures.GptOssTemplate }));
        var profile = ProviderThinkingProfiles.FromMetadata(ProviderTypes.Vllm, json.RootElement);
        Assert.Equal("reasoning", profile.ReasoningReplayField);
        Assert.False(profile.SupportsExactChatCounting);
        Assert.Equal(ProviderReasoningReplayPolicy.ToolTurns, profile.ReplayPolicy);
    }

    [Fact]
    public void ConfigurationRetainsModelReplayAndCapabilityFacts()
    {
        var profile = ProviderThinkingProfiles.FromTemplate(ProviderThinkingFixtures.Qwen3Template) with
        {
            SupportsImages = false,
            SupportsVideos = true,
            SupportsStructuredOutput = false
        };
        var configured = ProviderThinkingProfiles.Configured(ThinkingControl.Boolean("enable_thinking", "configured"), profile);
        Assert.Equal(profile.TemplateSha256, configured.TemplateSha256);
        Assert.Equal(profile.SourceUri, configured.SourceUri);
        Assert.Equal(profile.ReplayPolicy, configured.ReplayPolicy);
        Assert.Equal(profile.ReasoningReplayField, configured.ReasoningReplayField);
        Assert.False(configured.SupportsImages);
        Assert.True(configured.SupportsVideos);
        Assert.False(configured.SupportsStructuredOutput);
        Assert.Equal("enable_thinking", configured.Toggle.Keyword);
    }

    [Fact]
    public void ConfigurationCannotManufacturePinnedModelOffOrUntrainedEffort()
    {
        var gpt = ProviderThinkingProfiles.FromTemplate(ProviderThinkingFixtures.GptOssTemplate);
        var lowOff = new ThinkingControl("reasoning_effort", JsonSerializer.SerializeToElement("low"),
            JsonSerializer.SerializeToElement("none"), IsTopLevel: true, Source: "configured");
        Assert.Throws<ProviderProtocolException>(() => ProviderThinkingProfiles.Configured(lowOff, gpt));
        var flash = ProviderThinkingProfiles.FromTemplateFingerprint(
            "c3cf9e34abf4f9e36c2d72165aa9c132d3e2a725b6c2586aaa3a8af9d7a81041");
        Assert.Throws<ProviderProtocolException>(() => ProviderThinkingProfiles.Configured(
            lowOff with { OnValue = JsonSerializer.SerializeToElement("max") }, flash));
        Assert.Equal("reasoning_effort", ProviderThinkingProfiles.Configured(lowOff, flash).Toggle.Keyword);
        Assert.Equal(["off", "on"], ProviderThinkingProfiles.Configured(lowOff).SupportedSelections);
    }

    [Fact]
    public void AlternateKeywordCannotAddOffToPinnedAlwaysReasoningProfile()
    {
        var gpt = ProviderThinkingProfiles.FromTemplate(ProviderThinkingFixtures.GptOssTemplate);
        Assert.Throws<ProviderProtocolException>(() => ProviderThinkingProfiles.Configured(
            ThinkingControl.Boolean("enable_thinking", "configured"), gpt));
    }

    [Theory]
    [InlineData("enable_thinking", false, "\"high\"", "\"none\"")]
    [InlineData("enable_thinking", false, "false", "true")]
    [InlineData("enable_thinking", true, "true", "false")]
    [InlineData("thinking", false, "true", "false")]
    public void PinnedToggleRequiresProvedValuesAndPlacement(string keyword, bool top, string on, string off)
    {
        var qwen = ProviderThinkingProfiles.FromTemplate(ProviderThinkingFixtures.Qwen3Template);
        using var onJson = JsonDocument.Parse(on);
        using var offJson = JsonDocument.Parse(off);
        var control = new ThinkingControl(keyword, onJson.RootElement.Clone(), offJson.RootElement.Clone(), top, "configured");
        Assert.Throws<ProviderProtocolException>(() => ProviderThinkingProfiles.Configured(control, qwen));
        if (!top) Assert.Equal(["off", "on"], ProviderThinkingProfiles.Configured(control).SupportedSelections);
    }

    [Fact]
    public void ExplicitNativeCapabilitiesPreserveFalseAndDoNotInventAbsentValues()
    {
        using var json = JsonDocument.Parse("""
            {"capabilities":{"structured_output":false,"vision":true,"video":false}}
            """);
        var profile = ProviderThinkingProfiles.FromMetadata(ProviderTypes.TensorFold, json.RootElement);
        Assert.False(profile.SupportsStructuredOutput);
        Assert.True(profile.SupportsImages);
        Assert.False(profile.SupportsVideos);
        Assert.Null(profile.SupportsTools);
        Assert.Null(profile.SupportsReasoningWithTools);
        Assert.Empty(profile.SupportedSelections);
    }

    [Theory]
    [InlineData("""["low","low"]""")]
    [InlineData("""["low","bogus"]""")]
    [InlineData("""["on","off"]""")]
    [InlineData("""["low",1]""")]
    [InlineData("""["low","medium","high","xhigh","max","minimal","low"]""")]
    public void InvalidNativeEnumCannotAdvertiseEffort(string efforts)
    {
        using var json = JsonDocument.Parse("{\"capabilities\":{\"reasoning_efforts\":" + efforts + "}}");
        Assert.Empty(ProviderThinkingProfiles.FromMetadata(ProviderTypes.TensorFold, json.RootElement).SupportedSelections);
    }

    [Fact]
    public void NativeEnumsCannotExpandPinnedModelContract()
    {
        using var json = JsonDocument.Parse("""
            {"chat_template_sha256":"a4c9919cbbd4acdd51ccffe22da049264b1b73e59055fa58811a99efbd7c8146",
             "capabilities":{"reasoning_efforts":["minimal","low","medium","high","xhigh","max"]}}
            """);
        Assert.Equal(["low", "medium", "high"],
            ProviderThinkingProfiles.FromMetadata(ProviderTypes.TensorFold, json.RootElement).SupportedSelections);
    }

    [Theory]
    [InlineData("a4c9919cbbd4acdd51ccffe22da049264b1b73e59055fa58811a99efbd7c8146", "enable_thinking", true, false, false)]
    [InlineData("45690185067ea25c073bff2d3e425a45ee2564d2bbf6cdf7d885e139d460b8e0", "enable_thinking", true, false, false)]
    [InlineData("45690185067ea25c073bff2d3e425a45ee2564d2bbf6cdf7d885e139d460b8e0", "thinking", false, true, false)]
    [InlineData("a55ee1b1660128b7098723e0abcd92caa0788061051c62d51cbe87d9cf1974d8", "enable_thinking", true, false, true)]
    public void NativeControlsCannotContradictPinnedModel(string fingerprint, string keyword, bool on, bool off, bool top)
    {
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            chat_template_sha256 = fingerprint,
            capabilities = new { thinking_control = new { keyword, on_value = on, off_value = off, top_level = top } }
        }));
        Assert.Throws<ProviderProtocolException>(() =>
            ProviderThinkingProfiles.FromMetadata(ProviderTypes.TensorFold, json.RootElement));
    }

    [Fact]
    public void NativeDeepSeekControlCanRetainItsProvedThinkingKeyword()
    {
        using var json = JsonDocument.Parse("""
            {"chat_template_sha256":"45690185067ea25c073bff2d3e425a45ee2564d2bbf6cdf7d885e139d460b8e0",
             "capabilities":{"thinking_control":{"keyword":"thinking","on_value":true,"off_value":false,"top_level":false}}}
            """);
        var profile = ProviderThinkingProfiles.FromMetadata(ProviderTypes.TensorFold, json.RootElement);
        Assert.Equal(["off", "on"], profile.SupportedSelections);
        Assert.Equal("thinking", profile.Toggle.Keyword);
        Assert.False(profile.SupportsReasoningWithTools);
    }

    [Fact]
    public void NativeReasoningWithToolsCannotExpandPinnedDeepSeekLimit()
    {
        using var json = JsonDocument.Parse("""
            {"chat_template_sha256":"45690185067ea25c073bff2d3e425a45ee2564d2bbf6cdf7d885e139d460b8e0",
             "capabilities":{"thinking_control":{"keyword":"thinking","on_value":true,"off_value":false,"top_level":false},
                             "reasoning_with_tools":true}}
            """);
        Assert.Throws<ProviderProtocolException>(() =>
            ProviderThinkingProfiles.FromMetadata(ProviderTypes.TensorFold, json.RootElement));
    }

    [Fact]
    public void NativeReasoningWithToolsCanRestrictKnownSupport()
    {
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            chat_template = ProviderThinkingFixtures.Qwen3Template,
            capabilities = new { reasoning_with_tools = false }
        }));
        var profile = ProviderThinkingProfiles.FromMetadata(ProviderTypes.TensorFold, json.RootElement);
        Assert.Equal(["off", "on"], profile.SupportedSelections);
        Assert.False(profile.SupportsReasoningWithTools);
        Assert.Equal(["off"], profile.ToolChatSelections);
        Assert.Equal("enable_thinking", profile.Select("off").Keyword);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void NativeReasoningWithToolsCanDeclareUnknownModelSupport(bool supported)
    {
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            capabilities = new { reasoning_with_tools = supported }
        }));
        var profile = ProviderThinkingProfiles.FromMetadata(ProviderTypes.TensorFold, json.RootElement);
        Assert.Equal(supported, profile.SupportsReasoningWithTools);
        Assert.Empty(profile.SupportedSelections);
    }

    [Fact]
    public void UnknownExplicitBooleanFailsClosed()
    {
        Assert.Same(ThinkingControl.Unknown, ThinkingControl.Unknown.ForRequest(null));
        Assert.Throws<ProviderUnavailableException>(() => ThinkingControl.Unknown.ForRequest(false));
        Assert.Throws<ProviderUnavailableException>(() => ThinkingControl.Unknown.ForRequest(true));
    }

    [Fact]
    public void UnsupportedOffIsExpectedProviderUnavailability()
    {
        var control = ProviderThinkingProfiles.FromTemplate(ProviderThinkingFixtures.GptOssTemplate).Select("low");
        Assert.Same(control, control.ForRequest(null));
        Assert.Same(control, control.ForRequest(true));
        Assert.Throws<ProviderUnavailableException>(() => control.ForRequest(false));
    }

    [Fact]
    public void UnavailableToggleDoesNotProveNoReasoningOrGrantOff()
    {
        using var json = JsonDocument.Parse("""
            {"chat_template_sha256":"c3cf9e34abf4f9e36c2d72165aa9c132d3e2a725b6c2586aaa3a8af9d7a81041",
             "capabilities":{"thinking_control":{"supported":false}}}
            """);
        var profile = ProviderThinkingProfiles.FromMetadata(ProviderTypes.TensorFold, json.RootElement);
        Assert.Equal(["low", "medium", "xhigh"], profile.SupportedSelections);
        Assert.Throws<ProviderUnavailableException>(() => profile.Toggle.ForRequest(false));
        Assert.Throws<ProviderUnavailableException>(() => profile.Select("off"));
    }

    [Fact]
    public void ToolChatVocabularyContainsOnlyProvedOffForNonThinkingToolProtocol()
    {
        var profile = ProviderThinkingProfiles.FromTemplateFingerprint(
            "45690185067ea25c073bff2d3e425a45ee2564d2bbf6cdf7d885e139d460b8e0");
        Assert.Equal(["off", "on"], profile.SupportedSelections);
        Assert.Equal(["off"], profile.ToolChatSelections);
        Assert.Equal("off", profile.ToolChatReasoningEffortAliases!["none"]);
        Assert.Equal("thinking", profile.Select("on").Keyword);
    }

    [Fact]
    public void HarmonyRequiresItsNativeReplayContract()
    {
        var profile = ProviderThinkingProfiles.FromTemplate(ProviderThinkingFixtures.GptOssTemplate);
        Assert.True(profile.RequiresNativeHarmonyReplay);
        Assert.False(ProviderThinkingProfiles.FromTemplate(ProviderThinkingFixtures.Qwen3Template).RequiresNativeHarmonyReplay);
    }

    [Theory]
    [InlineData("reasoning_effort", "1", "0")]
    [InlineData("thinking_budget", "1.5", "0")]
    [InlineData("thinking_token_budget", "2147483648", "0")]
    [InlineData("thinking_budget_tokens", "-2", "0")]
    [InlineData("thinking_budget", "-1", "0")]
    [InlineData("reasoning_budget", "128", "0")]
    [InlineData("thinking_token_budget", "128", "-1")]
    [InlineData("thinking_token_budget", "0", "128")]
    public void InvalidNativeTopLevelControlIsUnknown(string keyword, string on, string off)
    {
        using var json = JsonDocument.Parse("{\"capabilities\":{\"thinking_control\":{\"keyword\":\"" + keyword
            + "\",\"on_value\":" + on + ",\"off_value\":" + off + ",\"top_level\":true}}}");
        Assert.Empty(ProviderThinkingProfiles.FromMetadata(ProviderTypes.TensorFold, json.RootElement).SupportedSelections);
    }

    [Theory]
    [InlineData("""{"capabilities":{"thinking_control":{"keyword":"reasoning_effort","on_value":"\ud800","off_value":"none","top_level":true}}}""")]
    [InlineData("""{"capabilities":{"reasoning_efforts":["\ud800"]}}""")]
    [InlineData("""{"chat_template_sha256":"\ud800"}""")]
    public void MalformedDecodedMetadataStringsDoNotEscapeBoundary(string json)
    {
        using var document = JsonDocument.Parse(json);
        Assert.Empty(ProviderThinkingProfiles.FromMetadata(ProviderTypes.TensorFold, document.RootElement).SupportedSelections);
    }

    [Theory]
    [InlineData("low", true)]
    [InlineData("none", false)]
    public void TokenizerEffortMatchesVllmGenerationNormalization(string effort, bool enabled)
    {
        var generation = new Dictionary<string, object?>();
        var counting = new Dictionary<string, object?>();
        var control = ThinkingControl.ReasoningEffort(effort);
        ThinkingControl.ApplyForGeneration(ProviderTypes.Vllm, generation, control, true);
        ThinkingControl.ApplyForPrompt(ProviderTypes.Vllm, counting, control, true);
        Assert.Equal(effort, ((JsonElement)generation["reasoning_effort"]!).GetString());
        Assert.False(counting.ContainsKey("reasoning_effort"));
        var kwargs = Assert.IsType<Dictionary<string, object?>>(counting["chat_template_kwargs"]);
        Assert.Equal(effort, ((JsonElement)kwargs["reasoning_effort"]!).GetString());
        Assert.Equal(enabled, ((JsonElement)kwargs["enable_thinking"]!).GetBoolean());
        Assert.Equal(JsonSerializer.Serialize(counting["chat_template_kwargs"]),
            JsonSerializer.Serialize(generation["chat_template_kwargs"]));
    }

    [Theory]
    [InlineData(ProviderTypes.LlamaCpp)]
    [InlineData(ProviderTypes.Vllm)]
    [InlineData(ProviderTypes.TensorFold)]
    public void ExplicitGradedSelectionActivatesOnlyItsProvedModelToggle(string type)
    {
        var profile = ProviderThinkingProfiles.FromTemplateFingerprint(
            "c3cf9e34abf4f9e36c2d72165aa9c132d3e2a725b6c2586aaa3a8af9d7a81041");
        var payload = new Dictionary<string, object?>();
        ThinkingControl.ApplyForGeneration(type, payload, profile.Select("low"), true);
        var kwargs = Assert.IsType<Dictionary<string, object?>>(payload["chat_template_kwargs"]);
        Assert.True(((JsonElement)kwargs["enable_thinking"]!).GetBoolean());
        Assert.Equal("low", ((JsonElement)payload["reasoning_effort"]!).GetString());
        var off = new Dictionary<string, object?>();
        ThinkingControl.ApplyForGeneration(type, off, profile.Select("off"), true);
        Assert.False(((JsonElement)Assert.IsType<Dictionary<string, object?>>(off["chat_template_kwargs"])
            ["enable_thinking"]!).GetBoolean());
        Assert.False(off.ContainsKey("reasoning_effort"));
    }

    [Fact]
    public void ConfiguredEffortActivationDoesNotTurnOffRequestsBackOn()
    {
        var original = ProviderThinkingProfiles.FromTemplateFingerprint(
            "c3cf9e34abf4f9e36c2d72165aa9c132d3e2a725b6c2586aaa3a8af9d7a81041");
        var control = new ThinkingControl("reasoning_effort", JsonSerializer.SerializeToElement("low"),
            JsonSerializer.SerializeToElement("none"), IsTopLevel: true);
        var configured = ProviderThinkingProfiles.Configured(control, original);
        var on = new Dictionary<string, object?>();
        ThinkingControl.ApplyForGeneration(ProviderTypes.Vllm, on, configured.Toggle.ForRequest(true), true);
        Assert.True(((JsonElement)Assert.IsType<Dictionary<string, object?>>(on["chat_template_kwargs"])
            ["enable_thinking"]!).GetBoolean());
        var off = new Dictionary<string, object?>();
        ThinkingControl.ApplyForGeneration(ProviderTypes.Vllm, off, configured.Select("off"), true);
        Assert.False(((JsonElement)Assert.IsType<Dictionary<string, object?>>(off["chat_template_kwargs"])
            ["enable_thinking"]!).GetBoolean());
    }

    [Fact]
    public void ExplicitBooleanPrecedenceAndDeepSeekSwitchArePreserved()
    {
        var kwargs = new Dictionary<string, object?> { ["enable_thinking"] = JsonSerializer.SerializeToElement(false), ["other"] = 7 };
        var counting = new Dictionary<string, object?> { ["chat_template_kwargs"] = kwargs };
        ThinkingControl.ApplyForPrompt(ProviderTypes.Vllm, counting, ThinkingControl.ReasoningEffort("high"), true);
        Assert.False(((JsonElement)kwargs["enable_thinking"]!).GetBoolean());
        Assert.Equal(7, kwargs["other"]);
        var deepSeek = new Dictionary<string, object?>();
        ThinkingControl.ApplyForPrompt(ProviderTypes.Vllm, deepSeek, ThinkingControl.Boolean("thinking", "pinned-template"), true);
        var deepSeekKwargs = Assert.IsType<Dictionary<string, object?>>(deepSeek["chat_template_kwargs"]);
        Assert.True(((JsonElement)deepSeekKwargs["thinking"]!).GetBoolean());
        Assert.False(deepSeekKwargs.ContainsKey("enable_thinking"));
    }

    [Fact]
    public void DefaultNeverAddsTemplateArgumentsInPromptOrGeneration()
    {
        var generation = new Dictionary<string, object?>();
        var counting = new Dictionary<string, object?>();
        ThinkingControl.Unknown.Apply(generation, true);
        ThinkingControl.ApplyForPrompt(ProviderTypes.Vllm, counting, ThinkingControl.Unknown, true);
        Assert.Empty(generation);
        Assert.Empty(counting);
    }
}

// Official source fixtures captured on 2026-10-11; these exact templates are
// independent regression inputs for the pinned SHA and interpolation contracts.
internal static class ProviderThinkingFixtures
{
    internal const string Qwen3Template = "{%- if tools %}\n    {{- '<|im_start|>system\\n' }}\n    {%- if messages[0].role == 'system' %}\n        {{- messages[0].content + '\\n\\n' }}\n    {%- endif %}\n    {{- \"# Tools\\n\\nYou may call one or more functions to assist with the user query.\\n\\nYou are provided with function signatures within <tools></tools> XML tags:\\n<tools>\" }}\n    {%- for tool in tools %}\n        {{- \"\\n\" }}\n        {{- tool | tojson }}\n    {%- endfor %}\n    {{- \"\\n</tools>\\n\\nFor each function call, return a json object with function name and arguments within <tool_call></tool_call> XML tags:\\n<tool_call>\\n{\\\"name\\\": <function-name>, \\\"arguments\\\": <args-json-object>}\\n</tool_call><|im_end|>\\n\" }}\n{%- else %}\n    {%- if messages[0].role == 'system' %}\n        {{- '<|im_start|>system\\n' + messages[0].content + '<|im_end|>\\n' }}\n    {%- endif %}\n{%- endif %}\n{%- set ns = namespace(multi_step_tool=true, last_query_index=messages|length - 1) %}\n{%- for message in messages[::-1] %}\n    {%- set index = (messages|length - 1) - loop.index0 %}\n    {%- if ns.multi_step_tool and message.role == \"user\" and message.content is string and not(message.content.startswith('<tool_response>') and message.content.endswith('</tool_response>')) %}\n        {%- set ns.multi_step_tool = false %}\n        {%- set ns.last_query_index = index %}\n    {%- endif %}\n{%- endfor %}\n{%- for message in messages %}\n    {%- if message.content is string %}\n        {%- set content = message.content %}\n    {%- else %}\n        {%- set content = '' %}\n    {%- endif %}\n    {%- if (message.role == \"user\") or (message.role == \"system\" and not loop.first) %}\n        {{- '<|im_start|>' + message.role + '\\n' + content + '<|im_end|>' + '\\n' }}\n    {%- elif message.role == \"assistant\" %}\n        {%- set reasoning_content = '' %}\n        {%- if message.reasoning_content is string %}\n            {%- set reasoning_content = message.reasoning_content %}\n        {%- else %}\n            {%- if '</think>' in content %}\n                {%- set reasoning_content = content.split('</think>')[0].rstrip('\\n').split('<think>')[-1].lstrip('\\n') %}\n                {%- set content = content.split('</think>')[-1].lstrip('\\n') %}\n            {%- endif %}\n        {%- endif %}\n        {%- if loop.index0 > ns.last_query_index %}\n            {%- if loop.last or (not loop.last and reasoning_content) %}\n                {{- '<|im_start|>' + message.role + '\\n<think>\\n' + reasoning_content.strip('\\n') + '\\n</think>\\n\\n' + content.lstrip('\\n') }}\n            {%- else %}\n                {{- '<|im_start|>' + message.role + '\\n' + content }}\n            {%- endif %}\n        {%- else %}\n            {{- '<|im_start|>' + message.role + '\\n' + content }}\n        {%- endif %}\n        {%- if message.tool_calls %}\n            {%- for tool_call in message.tool_calls %}\n                {%- if (loop.first and content) or (not loop.first) %}\n                    {{- '\\n' }}\n                {%- endif %}\n                {%- if tool_call.function %}\n                    {%- set tool_call = tool_call.function %}\n                {%- endif %}\n                {{- '<tool_call>\\n{\"name\": \"' }}\n                {{- tool_call.name }}\n                {{- '\", \"arguments\": ' }}\n                {%- if tool_call.arguments is string %}\n                    {{- tool_call.arguments }}\n                {%- else %}\n                    {{- tool_call.arguments | tojson }}\n                {%- endif %}\n                {{- '}\\n</tool_call>' }}\n            {%- endfor %}\n        {%- endif %}\n        {{- '<|im_end|>\\n' }}\n    {%- elif message.role == \"tool\" %}\n        {%- if loop.first or (messages[loop.index0 - 1].role != \"tool\") %}\n            {{- '<|im_start|>user' }}\n        {%- endif %}\n        {{- '\\n<tool_response>\\n' }}\n        {{- content }}\n        {{- '\\n</tool_response>' }}\n        {%- if loop.last or (messages[loop.index0 + 1].role != \"tool\") %}\n            {{- '<|im_end|>\\n' }}\n        {%- endif %}\n    {%- endif %}\n{%- endfor %}\n{%- if add_generation_prompt %}\n    {{- '<|im_start|>assistant\\n' }}\n    {%- if enable_thinking is defined and enable_thinking is false %}\n        {{- '<think>\\n\\n</think>\\n\\n' }}\n    {%- endif %}\n{%- endif %}";
    internal const string GptOssTemplate = "{#-\n  In addition to the normal inputs of `messages` and `tools`, this template also accepts the\n  following kwargs:\n  - \"builtin_tools\": A list, can contain \"browser\" and/or \"python\".\n  - \"model_identity\": A string that optionally describes the model identity.\n  - \"reasoning_effort\": A string that describes the reasoning effort, defaults to \"medium\".\n #}\n\n{#- Tool Definition Rendering ============================================== #}\n{%- macro render_typescript_type(param_spec, required_params, is_nullable=false) -%}\n    {%- if param_spec.type == \"array\" -%}\n        {%- if param_spec['items'] -%}\n            {%- if param_spec['items']['type'] == \"string\" -%}\n                {{- \"string[]\" }}\n            {%- elif param_spec['items']['type'] == \"number\" -%}\n                {{- \"number[]\" }}\n            {%- elif param_spec['items']['type'] == \"integer\" -%}\n                {{- \"number[]\" }}\n            {%- elif param_spec['items']['type'] == \"boolean\" -%}\n                {{- \"boolean[]\" }}\n            {%- else -%}\n                {%- set inner_type = render_typescript_type(param_spec['items'], required_params) -%}\n                {%- if inner_type == \"object | object\" or inner_type|length > 50 -%}\n                    {{- \"any[]\" }}\n                {%- else -%}\n                    {{- inner_type + \"[]\" }}\n                {%- endif -%}\n            {%- endif -%}\n            {%- if param_spec.nullable -%}\n                {{- \" | null\" }}\n            {%- endif -%}\n        {%- else -%}\n            {{- \"any[]\" }}\n            {%- if param_spec.nullable -%}\n                {{- \" | null\" }}\n            {%- endif -%}\n        {%- endif -%}\n    {%- elif param_spec.type is defined and param_spec.type is iterable and param_spec.type is not string and param_spec.type is not mapping and param_spec.type[0] is defined -%}\n        {#- Handle array of types like [\"object\", \"object\"] from Union[dict, list] #}\n        {%- if param_spec.type | length > 1 -%}\n            {{- param_spec.type | join(\" | \") }}\n        {%- else -%}\n            {{- param_spec.type[0] }}\n        {%- endif -%}\n    {%- elif param_spec.oneOf -%}\n        {#- Handle oneOf schemas - check for complex unions and fallback to any #}\n        {%- set has_object_variants = false -%}\n        {%- for variant in param_spec.oneOf -%}\n            {%- if variant.type == \"object\" -%}\n                {%- set has_object_variants = true -%}\n            {%- endif -%}\n        {%- endfor -%}\n        {%- if has_object_variants and param_spec.oneOf|length > 1 -%}\n            {{- \"any\" }}\n        {%- else -%}\n            {%- for variant in param_spec.oneOf -%}\n                {{- render_typescript_type(variant, required_params) -}}\n                {%- if variant.description %}\n                    {{- \"// \" + variant.description }}\n                {%- endif -%}\n                {%- if variant.default is defined %}\n                    {{ \"// default: \" + variant.default|tojson }}\n                {%- endif -%}\n                {%- if not loop.last %}\n                    {{- \" | \" }}\n                {% endif -%}\n            {%- endfor -%}\n        {%- endif -%}\n    {%- elif param_spec.type == \"string\" -%}\n        {%- if param_spec.enum -%}\n            {{- '\"' + param_spec.enum|join('\" | \"') + '\"' -}}\n        {%- else -%}\n            {{- \"string\" }}\n            {%- if param_spec.nullable %}\n                {{- \" | null\" }}\n            {%- endif -%}\n        {%- endif -%}\n    {%- elif param_spec.type == \"number\" -%}\n        {{- \"number\" }}\n    {%- elif param_spec.type == \"integer\" -%}\n        {{- \"number\" }}\n    {%- elif param_spec.type == \"boolean\" -%}\n        {{- \"boolean\" }}\n\n    {%- elif param_spec.type == \"object\" -%}\n        {%- if param_spec.properties -%}\n            {{- \"{\\n\" }}\n            {%- for prop_name, prop_spec in param_spec.properties.items() -%}\n                {{- prop_name -}}\n                {%- if prop_name not in (param_spec.required or []) -%}\n                    {{- \"?\" }}\n                {%- endif -%}\n                {{- \": \" }}\n                {{ render_typescript_type(prop_spec, param_spec.required or []) }}\n                {%- if not loop.last -%}\n                    {{-\", \" }}\n                {%- endif -%}\n            {%- endfor -%}\n            {{- \"}\" }}\n        {%- else -%}\n            {{- \"object\" }}\n        {%- endif -%}\n    {%- else -%}\n        {{- \"any\" }}\n    {%- endif -%}\n{%- endmacro -%}\n\n{%- macro render_tool_namespace(namespace_name, tools) -%}\n    {{- \"## \" + namespace_name + \"\\n\\n\" }}\n    {{- \"namespace \" + namespace_name + \" {\\n\\n\" }}\n    {%- for tool in tools %}\n        {%- set tool = tool.function %}\n        {{- \"// \" + tool.description + \"\\n\" }}\n        {{- \"type \"+ tool.name + \" = \" }}\n        {%- if tool.parameters and tool.parameters.properties %}\n            {{- \"(_: {\\n\" }}\n            {%- for param_name, param_spec in tool.parameters.properties.items() %}\n                {%- if param_spec.description %}\n                    {{- \"// \" + param_spec.description + \"\\n\" }}\n                {%- endif %}\n                {{- param_name }}\n                {%- if param_name not in (tool.parameters.required or []) -%}\n                    {{- \"?\" }}\n                {%- endif -%}\n                {{- \": \" }}\n                {{- render_typescript_type(param_spec, tool.parameters.required or []) }}\n                {%- if param_spec.default is defined -%}\n                    {%- if param_spec.enum %}\n                        {{- \", // default: \" + param_spec.default }}\n                    {%- elif param_spec.oneOf %}\n                        {{- \"// default: \" + param_spec.default }}\n                    {%- else %}\n                        {{- \", // default: \" + param_spec.default|tojson }}\n                    {%- endif -%}\n                {%- endif -%}\n                {%- if not loop.last %}\n                    {{- \",\\n\" }}\n                {%- else %}\n                    {{- \",\\n\" }}\n                {%- endif -%}\n            {%- endfor %}\n            {{- \"}) => any;\\n\\n\" }}\n        {%- else -%}\n            {{- \"() => any;\\n\\n\" }}\n        {%- endif -%}\n    {%- endfor %}\n    {{- \"} // namespace \" + namespace_name }}\n{%- endmacro -%}\n\n{%- macro render_builtin_tools(browser_tool, python_tool) -%}\n    {%- if browser_tool %}\n        {{- \"## browser\\n\\n\" }}\n        {{- \"// Tool for browsing.\\n\" }}\n        {{- \"// The `cursor` appears in brackets before each browsing display: `[{cursor}]`.\\n\" }}\n        {{- \"// Cite information from the tool using the following format:\\n\" }}\n        {{- \"// `【{cursor}†L{line_start}(-L{line_end})?】`, for example: `【6†L9-L11】` or `【8†L3】`.\\n\" }}\n        {{- \"// Do not quote more than 10 words directly from the tool output.\\n\" }}\n        {{- \"// sources=web (default: web)\\n\" }}\n        {{- \"namespace browser {\\n\\n\" }}\n        {{- \"// Searches for information related to `query` and displays `topn` results.\\n\" }}\n        {{- \"type search = (_: {\\n\" }}\n        {{- \"query: string,\\n\" }}\n        {{- \"topn?: number, // default: 10\\n\" }}\n        {{- \"source?: string,\\n\" }}\n        {{- \"}) => any;\\n\\n\" }}\n        {{- \"// Opens the link `id` from the page indicated by `cursor` starting at line number `loc`, showing `num_lines` lines.\\n\" }}\n        {{- \"// Valid link ids are displayed with the formatting: `【{id}†.*】`.\\n\" }}\n        {{- \"// If `cursor` is not provided, the most recent page is implied.\\n\" }}\n        {{- \"// If `id` is a string, it is treated as a fully qualified URL associated with `source`.\\n\" }}\n        {{- \"// If `loc` is not provided, the viewport will be positioned at the beginning of the document or centered on the most relevant passage, if available.\\n\" }}\n        {{- \"// Use this function without `id` to scroll to a new location of an opened page.\\n\" }}\n        {{- \"type open = (_: {\\n\" }}\n        {{- \"id?: number | string, // default: -1\\n\" }}\n        {{- \"cursor?: number, // default: -1\\n\" }}\n        {{- \"loc?: number, // default: -1\\n\" }}\n        {{- \"num_lines?: number, // default: -1\\n\" }}\n        {{- \"view_source?: boolean, // default: false\\n\" }}\n        {{- \"source?: string,\\n\" }}\n        {{- \"}) => any;\\n\\n\" }}\n        {{- \"// Finds exact matches of `pattern` in the current page, or the page given by `cursor`.\\n\" }}\n        {{- \"type find = (_: {\\n\" }}\n        {{- \"pattern: string,\\n\" }}\n        {{- \"cursor?: number, // default: -1\\n\" }}\n        {{- \"}) => any;\\n\\n\" }}\n        {{- \"} // namespace browser\\n\\n\" }}\n    {%- endif -%}\n\n    {%- if python_tool %}\n        {{- \"## python\\n\\n\" }}\n        {{- \"Use this tool to execute Python code in your chain of thought. The code will not be shown to the user. This tool should be used for internal reasoning, but not for code that is intended to be visible to the user (e.g. when creating plots, tables, or files).\\n\\n\" }}\n        {{- \"When you send a message containing Python code to python, it will be executed in a stateful Jupyter notebook environment. python will respond with the output of the execution or time out after 120.0 seconds. The drive at '/mnt/data' can be used to save and persist user files. Internet access for this session is UNKNOWN. Depends on the cluster.\\n\\n\" }}\n    {%- endif -%}\n{%- endmacro -%}\n\n{#- System Message Construction ============================================ #}\n{%- macro build_system_message() -%}\n    {%- if model_identity is not defined %}\n        {%- set model_identity = \"You are ChatGPT, a large language model trained by OpenAI.\" %}\n    {%- endif %}\n    {{- model_identity + \"\\n\" }}\n    {{- \"Knowledge cutoff: 2024-06\\n\" }}\n    {{- \"Current date: \" + strftime_now(\"%Y-%m-%d\") + \"\\n\\n\" }}\n    {%- if reasoning_effort is not defined %}\n        {%- set reasoning_effort = \"medium\" %}\n    {%- endif %}\n    {{- \"Reasoning: \" + reasoning_effort + \"\\n\\n\" }}\n    {%- if builtin_tools %}\n        {{- \"# Tools\\n\\n\" }}\n        {%- set available_builtin_tools = namespace(browser=false, python=false) %}\n        {%- for tool in builtin_tools %}\n            {%- if tool == \"browser\" %}\n                {%- set available_builtin_tools.browser = true %}\n            {%- elif tool == \"python\" %}\n                {%- set available_builtin_tools.python = true %}\n            {%- endif %}\n        {%- endfor %}\n        {{- render_builtin_tools(available_builtin_tools.browser, available_builtin_tools.python) }}\n    {%- endif -%}\n    {{- \"# Valid channels: analysis, commentary, final. Channel must be included for every message.\" }}\n    {%- if tools -%}\n        {{- \"\\nCalls to these tools must go to the commentary channel: 'functions'.\" }}\n    {%- endif -%}\n{%- endmacro -%}\n\n{#- Main Template Logic ================================================= #}\n{#- Set defaults #}\n\n{#- Render system message #}\n{{- \"<|start|>system<|message|>\" }}\n{{- build_system_message() }}\n{{- \"<|end|>\" }}\n\n{#- Extract developer message #}\n{%- if messages[0].role == \"developer\" or messages[0].role == \"system\" %}\n    {%- set developer_message = messages[0].content %}\n    {%- set loop_messages = messages[1:] %}\n{%- else %}\n    {%- set developer_message = \"\" %}\n    {%- set loop_messages = messages %}\n{%- endif %}\n\n{#- Render developer message #}\n{%- if developer_message or tools %}\n    {{- \"<|start|>developer<|message|>\" }}\n    {%- if developer_message %}\n        {{- \"# Instructions\\n\\n\" }}\n        {{- developer_message }}\n        {{- \"\\n\\n\" }}\n    {%- endif %}\n    {%- if tools -%}\n        {{- \"# Tools\\n\\n\" }}\n        {{- render_tool_namespace(\"functions\", tools) }}\n    {%- endif -%}\n    {{- \"<|end|>\" }}\n{%- endif %}\n\n{#- Render messages #}\n{%- set last_tool_call = namespace(name=none) %}\n{%- for message in loop_messages -%}\n    {#- At this point only assistant/user/tool messages should remain #}\n    {%- if message.role == 'assistant' -%}\n        {#- Checks to ensure the messages are being passed in the format we expect #}\n        {%- if \"content\" in message %}\n            {%- if \"<|channel|>analysis<|message|>\" in message.content or \"<|channel|>final<|message|>\" in message.content %}\n                {{- raise_exception(\"You have passed a message containing <|channel|> tags in the content field. Instead of doing this, you should pass analysis messages (the string between '<|message|>' and '<|end|>') in the 'thinking' field, and final messages (the string between '<|message|>' and '<|end|>') in the 'content' field.\") }}\n            {%- endif %}\n        {%- endif %}\n        {%- if \"thinking\" in message %}\n            {%- if \"<|channel|>analysis<|message|>\" in message.thinking or \"<|channel|>final<|message|>\" in message.thinking %}\n                {{- raise_exception(\"You have passed a message containing <|channel|> tags in the thinking field. Instead of doing this, you should pass analysis messages (the string between '<|message|>' and '<|end|>') in the 'thinking' field, and final messages (the string between '<|message|>' and '<|end|>') in the 'content' field.\") }}\n            {%- endif %}\n        {%- endif %}\n        {%- if \"tool_calls\" in message %}\n            {#- We need very careful handling here - we want to drop the tool call analysis message if the model #}\n            {#- has output a later <|final|> message, but otherwise we want to retain it. This is the only case #}\n            {#- when we render CoT/analysis messages in inference. #}\n            {%- set future_final_message = namespace(found=false) %}\n            {%- for future_message in loop_messages[loop.index:] %}\n                {%- if future_message.role == 'assistant' and \"tool_calls\" not in future_message %}\n                    {%- set future_final_message.found = true %}\n                {%- endif %}\n            {%- endfor %}\n            {#- We assume max 1 tool call per message, and so we infer the tool call name #}\n            {#- in \"tool\" messages from the most recent assistant tool call name #}\n            {%- set tool_call = message.tool_calls[0] %}\n            {%- if tool_call.function %}\n                {%- set tool_call = tool_call.function %}\n            {%- endif %}\n            {%- if message.content and message.thinking %}\n                {{- raise_exception(\"Cannot pass both content and thinking in an assistant message with tool calls! Put the analysis message in one or the other, but not both.\") }}\n            {%- elif message.content and not future_final_message.found %}\n                {{- \"<|start|>assistant<|channel|>analysis<|message|>\" + message.content + \"<|end|>\" }}\n            {%- elif message.thinking and not future_final_message.found %}\n                {{- \"<|start|>assistant<|channel|>analysis<|message|>\" + message.thinking + \"<|end|>\" }}\n            {%- endif %}\n            {{- \"<|start|>assistant to=\" }}\n            {{- \"functions.\" + tool_call.name + \"<|channel|>commentary \" }}\n            {{- (tool_call.content_type if tool_call.content_type is defined else \"json\") + \"<|message|>\" }}\n            {{- tool_call.arguments|tojson }}\n            {{- \"<|call|>\" }}\n            {%- set last_tool_call.name = tool_call.name %}\n        {%- elif loop.last and not add_generation_prompt %}\n            {#- Only render the CoT if the final turn is an assistant turn and add_generation_prompt is false #}\n            {#- This is a situation that should only occur in training, never in inference. #}\n            {%- if \"thinking\" in message %}\n                {{- \"<|start|>assistant<|channel|>analysis<|message|>\" + message.thinking + \"<|end|>\" }}\n            {%- endif %}\n            {#- <|return|> indicates the end of generation, but <|end|> does not #}\n            {#- <|return|> should never be an input to the model, but we include it as the final token #}\n            {#- when training, so the model learns to emit it. #}\n            {{- \"<|start|>assistant<|channel|>final<|message|>\" + message.content + \"<|return|>\" }}\n        {%- else %}\n            {#- CoT is dropped during all previous turns, so we never render it for inference #}\n            {{- \"<|start|>assistant<|channel|>final<|message|>\" + message.content + \"<|end|>\" }}\n            {%- set last_tool_call.name = none %}\n        {%- endif %}\n    {%- elif message.role == 'tool' -%}\n        {%- if last_tool_call.name is none %}\n            {{- raise_exception(\"Message has tool role, but there was no previous assistant message with a tool call!\") }}\n        {%- endif %}\n        {{- \"<|start|>functions.\" + last_tool_call.name }}\n        {{- \" to=assistant<|channel|>commentary<|message|>\" + message.content|tojson + \"<|end|>\" }}\n    {%- elif message.role == 'user' -%}\n        {{- \"<|start|>user<|message|>\" + message.content + \"<|end|>\" }}\n    {%- endif -%}\n{%- endfor -%}\n\n{#- Generation prompt #}\n{%- if add_generation_prompt -%}\n<|start|>assistant\n{%- endif -%}";
}
