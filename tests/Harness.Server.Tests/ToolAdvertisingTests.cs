using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

// Source/wire contract checks, not a test that an LLM will choose a tool or use it
// successfully. No example invokes a provider, modifies files or schedules work.
public sealed class ToolAdvertisingTests
{
    // Every foreground tool some role is offered: the root catalogue, then team, which only members have (a root sends with
    // subagent).
    internal static readonly IReadOnlyList<HarnessToolDefinition> Offered = [.. HarnessToolCatalog.All, SubagentTools.TeamDefinition];

    public static IEnumerable<object[]> Examples()
    {
        const string id = "11111111-1111-4111-8111-111111111111";
        (string Name, string Trigger, string Json)[] examples = [
            ("exec", "builds", "{\"command\":\"printf ready\"}"),
            ("playwright_page", "web UIs", "{\"action\":\"open\",\"url\":\"https://example.org\"}"),
            ("playwright_act", "element refs", "{\"action\":\"click\",\"target\":\"e12\"}"),
            ("playwright_inspect", "console log", "{\"action\":\"console\",\"level\":\"error\"}"),
            ("web_search", "current facts", "{\"query\":\"site:learn.microsoft.com ASP.NET Core\",\"count\":3}"),
            ("web_fetch", "documentation", "{\"url\":\"https://learn.microsoft.com/dotnet/core/whats-new/dotnet-10/overview\"}"),
            ("exec_interactive", "interactive", "{\"action\":\"start\",\"command\":\"python3 -i\"}"),
            ("exec_status", "output tails", "{\"job_id\":\"" + id + "\",\"wait_seconds\":30}"),
            ("exec_history", "background exec jobs", "{}"),
            ("exec_cancel", "Cancel", "{\"job_id\":\"" + id + "\"}"),
            ("context_status", "capacity", "{}"),
            ("context_compact", "continuing", "{\"hint\":\"Keep current restrictions and unverified checks.\"}"),
            ("file_list", "workspace paths", "{\"path\":\".\",\"glob\":\"*.cs\",\"recursive\":true}"),
            ("file_search", "text/code", "{\"query\":\"HandleAsync\",\"path\":\"src\"}"),
            ("file_read", "before edits", "{\"path\":\"src/app.cs\",\"start_line\":1,\"end_line\":30}"),
            ("file_edit", "unique exact", "{\"path\":\"src/app.cs\",\"old_text\":\"old\",\"new_text\":\"new\"}"),
            ("file_create", "create/replace", "{\"path\":\"out/report.md\",\"content\":\"Verified findings.\"}"),
            ("attach_file", "attachment", "{\"path\":\"out/report.md\"}"),
            ("tts", "spoken output", "{\"text\":\"Here are the verified results.\"}"),
            ("image_generate", "Create an image from text", "{\"prompt\":\"A blue ceramic cup on a wooden table\",\"negative_prompt\":\"blur, watermark\"}"),
            ("image_edit", "Repaint an existing image", "{\"source_image\":\"out/cup.png\",\"prompt\":\"A red cup\",\"negative_prompt\":\"blur\",\"areas\":[{\"left\":20,\"top\":30,\"right\":60,\"bottom\":80}]}"),
            ("image_upscale", "Enlarge an image", "{\"source_image\":\"out/cup.png\",\"scale\":2}"),
            ("video_generate", "Make a short video", "{\"start_image\":\"out/cup.png\",\"prompt\":\"Steam rises from the cup\",\"background\":true}"),
            ("media_view", "actual media input", "{\"path\":\"out/screenshot.png\"}"),
            ("skill_lookup", "unfamiliar work", "{\"query\":\"PostgreSQL migration failure recovery\"}"),
            ("skill_save", "asks to make or save a skill", "{\"note\":\"Restore a minified bundle's source: extract, format, diff against the original.\"}"),
            ("memory_search", "past decisions", "{\"query\":\"Preferred test deployment environment\"}"),
            ("memory_get", "what became of a memory_edit request", "{\"id\":\"memory:" + id + "\"}"),
            ("memory_list", "no query needed", "{}"),
            ("memory_edit", "future tasks", "{\"action\":\"remember\",\"content\":\"The user prefers isolated test databases.\"}"),
            ("cron_list", "schedules", "{}"),
            ("cron_edit", "recurring work", "{\"action\":\"create\",\"prompt\":\"Perform the requested daily report.\",\"interval_seconds\":86400}"),
            ("yield_until", "future check", "{\"delay_seconds\":60,\"reason\":\"Check the requested remote result.\"}"),
            ("ask_user", "blocking choice", "{\"questions\":[{\"prompt\":\"Which deployment scope is authorized?\",\"choices\":[{\"label\":\"Test only\"},{\"label\":\"Do not deploy\"}]}]}"),
            ("subagent", "scoped work", "{\"action\":\"create\",\"title\":\"Review parser\",\"prompt\":\"Read the parser and its tests; report edge cases without editing files.\"}"),
            ("ledger", "what the user asked for and has not got yet", "{\"parts\":[{\"id\":\"book-hotel\",\"title\":\"Book the hotel in Porto, two nights\"}]}"),
            ("team", "final call", "{\"action\":\"wait\",\"for\":\"all\"}")
        ];
        return examples.Select(row => new object[] { row.Name, row.Trigger, row.Json });
    }

    [Theory]
    [MemberData(nameof(Examples))]
    public void EachToolAdvertisesAnActionableTriggerAndItsExampleParses(string name, string trigger, string json)
    {
        var tool = Assert.Single(Offered, item => item.Name == name);
        Assert.Contains(trigger, tool.Description, StringComparison.Ordinal);
        Assert.True(Parse(name, json), $"The selection example for {name} must satisfy the real argument parser.");
    }

    [Fact]
    public void EveryCurrentForegroundToolHasExactlyOneSelectionExample()
    {
        Assert.Equal(Offered.Select(tool => tool.Name), Examples().Select(row => (string)row[0]));
        Assert.Equal(36, HarnessToolCatalog.All.Count);
    }

    [Fact]
    public void ChildCatalogKeepsTeamAndOmitsDelegationContinuationsAndUserQuestions()
    {
        Assert.Equal(33, HarnessToolCatalog.ChildTools.Count);
        var expected = HarnessToolCatalog.All.Where(tool =>
            tool.Name is not (SubagentTools.SubagentName or YieldUntilTool.Name or AskUserTool.Name or TaskLedgerTool.Name)).Append(SubagentTools.TeamDefinition);
        Assert.Equal(expected.Select(tool => tool.Name), HarnessToolCatalog.ChildTools.Select(tool => tool.Name));
        foreach (var child in HarnessToolCatalog.ChildTools)
        {
            var parent = Assert.Single(Offered, tool => tool.Name == child.Name);
            Assert.Same(parent, child);
        }
        // A root messages its members with subagent; team is a member's tool.
        Assert.DoesNotContain(HarnessToolCatalog.All, tool => tool.Name == SubagentTools.TeamName);
        // The parent still has normal timer/clarification capability.
        Assert.Contains(HarnessToolCatalog.All, tool => tool.Name == YieldUntilTool.Name);
        Assert.Contains("blocking choice", AskUserTool.ToolDefinition.Description);
    }

    // Qwen-style XML tool calls carry each argument as parameter text. TensorFold's parser
    // types that text from the parameter's top-level JSON `type` only; an untyped union
    // such as anyOf arrives as a JSON string ("60") and fails validation.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EveryForegroundParameterDeclaresOneTopLevelTypeConsistentWithItsUnion(bool child) =>
        Assert.Empty(OneTypeViolations(child ? HarnessToolCatalog.ChildTools : HarnessToolCatalog.All));

    // The dynamic MCP family (docs/mcp.md#schemas) sits outside the static catalogues and their counts,
    // but its normalized definitions obey the same rule; a schema that cannot is never advertised.
    [Fact]
    public void NormalizedMcpDefinitionsObeyTheSameOneTypeRule()
    {
        var schemas = new[]
        {
            """{"properties":{"n":{"anyOf":[{"type":"integer"},{"type":"number"},{"type":"null"}]},"s":{"type":["string","null"]}}}""",
            """{"properties":{"mode":{"oneOf":[{"const":"a"},{"const":"b"}]},"tags":{"type":"array","items":{"type":"string"}}}}""",
            """{"properties":{"q":{"type":"string","anyOf":[{"type":["string","null"],"minLength":1}]}}}"""
        };
        var tools = schemas.Select((schema, index) => McpAdvertisedDefinition.Derive("srv", new McpAdvertisedTool($"t{index}", null, "d",
            JsonSerializer.Deserialize<JsonElement>(schema), null, null))).ToArray();
        Assert.All(tools, tool => Assert.Null(tool.SchemaError));
        Assert.Empty(OneTypeViolations(tools.Select(tool => new HarnessToolDefinition(tool.HarnessName, tool.Description,
            tool.InputSchema!.Value, RequiresStrictArguments: false)).ToArray()));
        Assert.Contains("another type", McpSchemaNormalizer.Normalize(JsonSerializer.Deserialize<JsonElement>(
            """{"properties":{"x":{"type":"string","anyOf":[{"type":"integer"}]}}}""")).Error, StringComparison.Ordinal);
    }

    // vLLM builds a grammar from the definitions and answers the whole request with HTTP 400 when one uses what xgrammar
    // cannot enforce (its has_xgrammar_unsupported_json_features).
    [Fact]
    public void NoToolParameterUsesASchemaFeatureThatVllmRefuses()
    {
        const System.Reflection.BindingFlags Fields = System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public
            | System.Reflection.BindingFlags.NonPublic;
        var declared = typeof(HarnessToolCatalog).Assembly.GetTypes()
            .Where(type => !type.ContainsGenericParameters)
            .SelectMany(type => type.GetFields(Fields).Where(field => field.FieldType == typeof(HarnessToolDefinition)))
            .Select(field => (HarnessToolDefinition)field.GetValue(null)!)
            .Concat(HarnessToolCatalog.All).Concat(HarnessToolCatalog.ChildTools).ToArray();
        Assert.Contains(declared, tool => tool.Name == PlaywrightPageTool.InspectName);
        Assert.Empty(declared.SelectMany(tool => Refused(tool.InputSchema, tool.Name)).Distinct());
        // A run's MCP tools say it in words instead, whatever part of the schema has it; a parameter may be named like a keyword.
        var mcp = ProviderFunctionSchema.ForMcp(McpSchemaNormalizer.Normalize(JsonSerializer.Deserialize<JsonElement>("""
            {"properties":{"day":{"type":"string","format":"date","maxLength":10,"description":"The day."},
              "id":{"$ref":"#/$defs/Id","description":"The item."},"name":{"type":"string","maxLength":9},
              "file":{"type":"string","format":"path","minLength":1},"step":{"type":["integer","null"],"multipleOf":5},
              "tags":{"type":"array","uniqueItems":true,"items":{"type":"string","pattern":"^a","minLength":2}},
              "env":{"type":"object","patternProperties":{"^[A-Z]+$":{"type":"string"}},"additionalProperties":false},
              "sizes":{"type":"array","items":{"type":["number","null"],"multipleOf":0.5}},
              "both":{"type":"object","allOf":[{"required":["a"]},{"required":["b"]}]},
              "pattern":{"type":"string","default":"minLength"},"minLength":{"type":"integer","enum":[1,2]}},
             "$defs":{"Id":{"type":"string","pattern":"^[a-z]+$","minLength":2,"maxLength":8}}}
            """)).Schema!.Value.GetRawText());
        Assert.Empty(Refused(mcp, "mcp"));
        JsonElement Parameter(string name) => mcp.GetProperty("properties").GetProperty(name);
        string? Description(string name) => Parameter(name).GetProperty("description").GetString();
        Assert.Equal("The day. At most 10 Unicode characters.", Description("day"));
        Assert.Equal("The item. Length: 2 to 8 Unicode characters.", Description("id"));
        Assert.Equal(9, Parameter("name").GetProperty("maxLength").GetInt32());
        Assert.Equal("format: \"path\".", Description("file"));
        Assert.Equal(1, Parameter("file").GetProperty("minLength").GetInt32());
        Assert.Equal("multipleOf: 5.", Description("step"));
        Assert.Equal("uniqueItems: true.", Description("tags"));
        Assert.Equal("At least 2 Unicode characters.", Parameter("tags").GetProperty("items").GetProperty("description").GetString());
        Assert.Equal("multipleOf: 0.5.", Parameter("sizes").GetProperty("items").GetProperty("description").GetString());
        Assert.Equal("additionalProperties: false. patternProperties: {\"^[A-Z]+$\":{\"type\":\"string\"}}.", Description("env"));
        Assert.False(Parameter("env").TryGetProperty("additionalProperties", out _));
        Assert.StartsWith("allOf: [", Description("both"), StringComparison.Ordinal);
        Assert.Equal("""{"type":"string","default":"minLength"}""", Parameter("pattern").GetRawText());
        Assert.Equal("""{"type":"integer","enum":[1,2]}""", Parameter("minLength").GetRawText());

        static IEnumerable<string> Refused(JsonElement node, string path) => node.ValueKind switch
        {
            JsonValueKind.Object => Features(node).Select(feature => $"{path}: {feature}")
                .Concat(node.EnumerateObject().SelectMany(property => Refused(property.Value, path + "." + property.Name))),
            JsonValueKind.Array => node.EnumerateArray().SelectMany(item => Refused(item, path)),
            _ => []
        };
        static IEnumerable<string> Features(JsonElement schema)
        {
            // A map of properties may name one "pattern" or "contains"; a schema's type is a string.
            if (!schema.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.String) yield break;
            bool Has(params string[] keywords) => keywords.Any(keyword => schema.TryGetProperty(keyword, out _));
            if (type.ValueEquals("string") && Has("pattern", "format") && Has("minLength", "maxLength")) yield return "length beside pattern or format";
            if (type.ValueEquals("string") && schema.TryGetProperty("format", out var format)
                && format.GetString() is not ("email" or "date" or "time" or "date-time" or "duration" or "ipv4" or "ipv6" or "hostname" or "uuid" or "uri"))
                yield return "format";
            if (type.ValueEquals("array") && Has("uniqueItems", "contains", "minContains", "maxContains")) yield return "array constraint";
            if (Has("multipleOf")) yield return "multipleOf";
            if (Has("propertyNames", "patternProperties")) yield return "property name constraint";
            if (schema.TryGetProperty("allOf", out var all) && all.GetArrayLength() > 1) yield return "allOf";
        }
    }

    private static List<string> OneTypeViolations(IEnumerable<HarnessToolDefinition> catalogue)
    {
        var violations = new List<string>();
        foreach (var tool in catalogue)
        {
            if (!tool.InputSchema.TryGetProperty("properties", out var properties)) continue;
            foreach (var parameter in properties.EnumerateObject())
            {
                if (!parameter.Value.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.String)
                {
                    violations.Add($"{tool.Name}.{parameter.Name}: no single top-level type");
                    continue;
                }
                foreach (var keyword in new[] { "anyOf", "oneOf", "allOf" })
                {
                    if (!parameter.Value.TryGetProperty(keyword, out var branches)) continue;
                    foreach (var branch in branches.EnumerateArray())
                        if (branch.TryGetProperty("type", out var branchType)
                            && (branchType.ValueKind != JsonValueKind.String
                                || branchType.GetString() != type.GetString()))
                            violations.Add($"{tool.Name}.{parameter.Name}: {keyword} branch contradicts its type");
                }
            }
        }
        return violations;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ActualHttpChatAndBothCountersAdvertiseIdenticalEffectiveTools(bool child)
    {
        var tools = child ? HarnessToolCatalog.ChildTools : HarnessToolCatalog.All;
        HarnessMessage[] messages = [HarnessMessage.User("Inspect the current work and choose any needed tools.")];
        using var chat = JsonDocument.Parse(OpenAiCompatibleRequestBuilder.SerializeChatRequest("model", messages, true, 128, tools: tools));
        using var llama = JsonDocument.Parse(OpenAiCompatibleRequestBuilder.SerializeApplyTemplateRequest(messages, tools: tools));
        using var vllm = JsonDocument.Parse(OpenAiCompatibleRequestBuilder.SerializeVllmTokenizeRequest("model", messages, "auto", tools));
        var wire = chat.RootElement.GetProperty("tools");
        Assert.Equal(tools.Count, wire.GetArrayLength());
        Assert.True(JsonElement.DeepEquals(wire, llama.RootElement.GetProperty("tools")));
        Assert.True(JsonElement.DeepEquals(wire, vllm.RootElement.GetProperty("tools")));
        Assert.Equal("auto", chat.RootElement.GetProperty("tool_choice").GetString());
        for (var index = 0; index < tools.Count; index++)
        {
            var definition = wire[index].GetProperty("function");
            Assert.Equal(tools[index].Name, definition.GetProperty("name").GetString());
            Assert.Equal(tools[index].Description, definition.GetProperty("description").GetString());
            Assert.True(definition.GetProperty("strict").GetBoolean());
            Assert.True(JsonElement.DeepEquals(tools[index].InputSchema, definition.GetProperty("parameters")));
        }
    }

    [Theory]
    [InlineData(false, false, false, false)]
    [InlineData(true, false, false, false)]
    [InlineData(false, true, false, false)]
    [InlineData(true, true, false, false)]
    [InlineData(false, false, true, false)]
    [InlineData(true, false, true, false)]
    [InlineData(false, true, true, false)]
    [InlineData(false, false, false, true)]
    [InlineData(true, true, true, true)]
    public async Task NativeAdapterCarriesEveryDefinitionWithoutSilentDeferredLoading(bool child, bool cloakBound, bool coding, bool languageTools)
    {
        var tools = HarnessToolCatalog.ForConversation(child, cloakBound, coding, languageTools);
        var runtime = new CaptureRuntime();
        var adapter = new CodexProviderAdapter(runtime, new("/test/codex", "/test/state", CodexSettings.DefaultRequiredVersion), new TestCodexAuthenticationScopeStore());
        var provider = new ProviderConfig(Guid.NewGuid(), Guid.NewGuid(), "Codex", ProviderTypes.Codex,
            null, "test-model", TimeSpan.FromSeconds(30), true, 0);
        await adapter.ExecuteTurnAsync(provider, new HarnessTurnRequest([HarnessMessage.User("Task")], provider.Model,
            Tools: tools, OrderedToolCallback: (_, _) => throw new InvalidOperationException("No example tool executes in this test.")),
            TestContext.Current.CancellationToken);
        var execution = Assert.IsType<CodexAppServerExecution>(runtime.Execution);
        Assert.NotNull(execution.DynamicTools);
        Assert.Equal(tools.Count, execution.DynamicTools.Count);
        var request = JsonSerializer.SerializeToElement(new CodexAppServerProtocol.ThreadStartParams(DynamicTools: execution.DynamicTools));
        var wire = request.GetProperty("dynamicTools");
        for (var index = 0; index < tools.Count; index++)
        {
            Assert.Equal(tools[index].Name, wire[index].GetProperty("name").GetString());
            Assert.Equal(tools[index].Description, wire[index].GetProperty("description").GetString());
            Assert.True(JsonElement.DeepEquals(tools[index].InputSchema, wire[index].GetProperty("inputSchema")));
            Assert.False(execution.DynamicTools[index].DeferLoading);
            Assert.False(wire[index].TryGetProperty("deferLoading", out _));
        }
    }

    [Fact]
    public void PrivateSubmissionFunctionsStayStageSpecificAndAreNotForegroundDiscoveryTools()
    {
        HarnessFunctionDefinition[] privateFunctions = [SkillLearningContract.DiscoveryFunction,
            SkillLearningWorker.DistillationFunction, SkillLearningContract.ReviewFunction, SkillUsageReview.Function];
        Assert.Equal(4, privateFunctions.Select(function => function.Name).Distinct(StringComparer.Ordinal).Count());
        foreach (var function in privateFunctions)
        {
            Assert.False(string.IsNullOrWhiteSpace(function.Description));
            Assert.DoesNotContain(HarnessToolCatalog.All, tool => tool.Name == function.Name);
            Assert.DoesNotContain(HarnessToolCatalog.ChildTools, tool => tool.Name == function.Name);
            using var request = JsonDocument.Parse(OpenAiCompatibleRequestBuilder.SerializePlainChatRequest("model",
                [HarnessMessage.User("Supplied stage evidence")], 512, function: function));
            var advertised = Assert.Single(request.RootElement.GetProperty("tools").EnumerateArray());
            Assert.Equal(function.Name, advertised.GetProperty("function").GetProperty("name").GetString());
            Assert.Equal(function.Description, advertised.GetProperty("function").GetProperty("description").GetString());
            Assert.Equal(function.Name, request.RootElement.GetProperty("tool_choice").GetProperty("function").GetProperty("name").GetString());
        }
    }

    [Theory]
    [InlineData("submit", "fill", "{\"target\":\"e1\",\"text\":\"query\"}", "snapshot")]
    [InlineData("full_page", "screenshot", "{}", "pdf")]
    [InlineData("high_resolution", "screenshot", "{}", "snapshot")]
    [InlineData("boxes", "snapshot", "{}", "screenshot")]
    [InlineData("include_static", "requests", "{}", "find")]
    [InlineData("clear", "console", "{}", "status")]
    public void BrowserBooleanAnnotationsMatchActionDependentParserRules(string flag, string action, string fields, string invalidAction)
    {
        var options = JsonSerializer.Deserialize<Dictionary<string, object>>(fields)!;
        options["action"] = action; options[flag] = true;
        Assert.True(PlaywrightPageTool.TryParseArguments(JsonSerializer.Serialize(options), out _, out var error), error);
        var definition = PlaywrightPageTool.Definitions.Single(tool => tool.Name == PlaywrightPageTool.ToolOf(action));
        Assert.Contains(action, definition.InputSchema.GetProperty("properties").GetProperty(flag).GetProperty("description").GetString());
        options["action"] = invalidAction;
        Assert.False(PlaywrightPageTool.TryParseArguments(JsonSerializer.Serialize(options), out _, out _));
    }

    private static bool Parse(string name, string json) => name switch
    {
        "web_search" => WebSearchTool.TryParseArguments(json, out _, out _),
        "web_fetch" => WebFetchTool.TryParseArguments(json, out _, out _),
        "exec" => ExecTool.TryParseArguments(json, out _, out _, out _, out _, out _, out _),
        "exec_interactive" => ExecInteractiveTool.TryParseArguments(json, out _, out _),
        "playwright_page" or "playwright_act" or "playwright_inspect" => PlaywrightPageTool.TryParseArguments(name, json, out _, out _),
        "exec_status" => ExecStatusTool.TryParseArguments(json, out _, out _),
        "exec_history" => ExecHistoryTool.TryParseArguments(json, out _, out _),
        "exec_cancel" => ExecCancelTool.TryParseArguments(json, out _, out _),
        "context_status" => ContextTools.TryParseStatusArguments(json, out _),
        "context_compact" => ContextTools.TryParseCompactArguments(json, out _, out _),
        "file_list" => FileTools.TryParseListArguments(json, out _, out _),
        "file_search" => FileTools.TryParseSearchArguments(json, out _, out _),
        "file_read" => FileTools.TryParseReadArguments(json, out _, out _),
        "file_edit" => FileTools.TryParseEditArguments(json, out _, out _),
        "file_create" => FileTools.TryParseCreateArguments(json, out _, out _),
        "attach_file" => AttachFileTool.TryParseArguments(json, out _, out _),
        "tts" => TextToSpeechTool.TryParseArguments(json, out _, out _),
        "image_generate" or "image_edit" or "image_upscale" or "video_generate" => ImageTools.TryParse(name, json, out _, out _),
        "media_view" => MediaViewTool.TryParseArguments(json, out _, out _),
        "skill_lookup" => SkillLookupTool.TryParseArguments(json, out _, out _),
        "skill_save" => SkillSaveTool.TryParseArguments(json, out _, out _),
        "memory_search" => MemoryTools.TryParseSearchArguments(json, out _, out _),
        "memory_get" => MemoryTools.TryParseGetArguments(json, out _, out _),
        "memory_list" => MemoryTools.TryParseListArguments(json, out _, out _),
        "memory_edit" => MemoryTools.TryParseEditArguments(json, out _, out _),
        "cron_list" => CronTools.TryParseListArguments(json, out _, out _),
        "cron_edit" => CronTools.TryParseEditArguments(json, out _, out _),
        TaskLedgerTool.Name => TaskLedgerTool.TryParseArguments(json, out _, out _),
        "yield_until" => YieldUntilTool.TryParseArguments(json, out _, out _),
        "ask_user" => AskUserTool.TryParseArguments(json, out _, out _),
        _ when SubagentTools.IsKnown(name) => SubagentTools.TryParseArguments(name, json, out _, out _),
        _ => throw new InvalidOperationException("No parser test exists for the advertised tool.")
    };

    private sealed class CaptureRuntime : ICodexAppServerRuntime
    {
        internal CodexAppServerExecution? Execution { get; private set; }
        public Task<CodexAppServerResult> ExecuteAsync(CodexAppServerLaunchOptions launchOptions,
            CodexAppServerProtocol.ClientInfo clientInfo, CodexAppServerExecution execution,
            Func<CodexAppServerProtocol.DynamicToolCallParams, CancellationToken, Task<CodexAppServerProtocol.DynamicToolCallResponse>>? dynamicToolHandler = null,
            TimeSpan? timeout = null, Func<string, ValueTask>? onContentDelta = null,
            Func<string, ValueTask>? onReasoningDelta = null, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested(); Execution = execution;
            return Task.FromResult(new CodexAppServerResult("thread", "turn", "completed", "Ready", ""));
        }
    }
}
