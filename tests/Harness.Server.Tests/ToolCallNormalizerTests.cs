using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

// Unit contracts of the central schema-driven normalizer and of the real
// RunWorker admission path (RunWorker.AdmitToolCall). Nothing executes.
public sealed class ToolCallNormalizerTests
{
    private const string Label = "vLLM";
    private const string JobId = "11111111-1111-4111-8111-111111111111";

    private static RunWorker.ToolAdmission Admit(string name, string arguments, bool child = false) =>
        RunWorker.AdmitToolCall(new HarnessToolCall("call_1", name, arguments), Label,
            child ? HarnessToolCatalog.ChildTools : HarnessToolCatalog.All);

    private static ToolCallNormalizer.ArgumentsResult Normalize(string tool, string arguments) =>
        ToolCallNormalizer.NormalizeArguments(tool, ToolCallNormalizer.ForegroundSchema(tool), arguments);

    // Spellings gemma4 sent in the group 8 tool-tuning bank, each with one meaning (DesktopActionAliases).
    [Theory]
    [InlineData("""{"actions":[{"op":"type","text":"Meeting at 3pm"}]}""", """{"actions":[{"op":"text","text":"Meeting at 3pm"}]}""")]
    [InlineData("""{"actions":[{"method":"text","op":"type","text":"notepad"},{"op":"key_chord","keys":["enter"]}]}""", """{"actions":[{"method":"type","op":"text","text":"notepad"},{"op":"key_chord","keys":["enter"]}]}""")]
    [InlineData("""{"frame_id":"f-1","actions":[{"op":"double_click","x":300,"y":420}]}""", """{"frame_id":"f-1","actions":[{"op":"click","x":300,"y":420,"count":2}]}""")]
    [InlineData("""{"actions":[{"op":"double_click","x":3,"y":4,"count":2,"button":"left"}]}""", """{"actions":[{"op":"click","x":3,"y":4,"count":2,"button":"left"}]}""")]
    [InlineData("""{"actions":[{"op":"press","key":"enter"}]}""", """{"actions":[{"op":"key_chord","keys":["enter"]}]}""")]
    [InlineData("""{"actions":[{"keys":["F5"],"op":"press"}]}""", """{"actions":[{"keys":["F5"],"op":"key_chord"}]}""")]
    [InlineData("""{"actions":[{"key":"Control","op":"key_down"},{"op":"key_up","key":"Control"}]}""", """{"actions":[{"op":"key_down","keys":["Control"]},{"op":"key_up","keys":["Control"]}]}""")]
    public void DesktopActionSpellingsWithOneMeaningRunAsTheRealOp(string received, string expected)
    {
        var result = Normalize(NodeTools.DesktopActName, received);
        Assert.Null(result.Error);
        Assert.NotEmpty(result.Corrections);
        Assert.True(System.Text.Json.Nodes.JsonNode.DeepEquals(System.Text.Json.Nodes.JsonNode.Parse(expected), System.Text.Json.Nodes.JsonNode.Parse(result.ArgumentsJson)), result.ArgumentsJson);
        // The tool's own strict parser accepts what runs.
        Assert.NotNull(JsonSerializer.Deserialize<NodeRunSession.DesktopActArguments>(result.ArgumentsJson, NodeToolJson.Strict));
        var admission = RunWorker.AdmitToolCall(new HarnessToolCall("call_1", NodeTools.DesktopActName, received), Label,
            [.. HarnessToolCatalog.All, .. NodeTools.DeviceDefinitions]);
        Assert.Null(admission.Error);
        Assert.Contains("Next time send", admission.Correction!.Note, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""{"actions":[{"op":"type","keys":["CTRL","S"]}]}""", "op 'key_chord'")]
    [InlineData("""{"actions":[{"op":"type"}]}""", "op 'text'")]
    [InlineData("""{"actions":[{"op":"double_click","x":1,"y":1,"count":3}]}""", "op 'click' with count")]
    [InlineData("""{"actions":[{"op":"press","keys":["CTRL","S"]}]}""", "op 'key_chord' with keys")]
    [InlineData("""{"actions":[{"op":"press","text":"hi"}]}""", "op 'text'")]
    [InlineData("""{"actions":[{"op":"click","x":1,"y":1},{"op":"press","key":"a","keys":["b"]}]}""", "actions[1]")]
    // A field the mapped op would ignore could change what is meant: Ctrl+S, a position to type at, a held key.
    [InlineData("""{"actions":[{"op":"press","key":"s","modifiers":["CTRL"]}]}""", "op 'key_chord' with keys")]
    [InlineData("""{"actions":[{"op":"press","key":"a","duration_ms":500}]}""", "op 'key_chord' with keys")]
    [InlineData("""{"actions":[{"op":"type","text":"hi","x":5,"y":6}]}""", "op 'text'")]
    [InlineData("""{"actions":[{"op":"type","text":7}]}""", "op 'text'")]
    [InlineData("""{"actions":[{"op":"double_click","x":1,"y":1,"text":"a"}]}""", "op 'click' with count 2")]
    [InlineData("""{"actions":[{"op":"press","key":7,"keys":["F5"]}]}""", "op 'key_chord' with keys")]
    public void AmbiguousDesktopActionSpellingsAreRefusedNamingTheOp(string received, string named)
    {
        var result = Normalize(NodeTools.DesktopActName, received);
        Assert.NotNull(result.Error);
        Assert.Contains(named, result.Error, StringComparison.Ordinal);
        Assert.Contains("Nothing was done.", result.Error, StringComparison.Ordinal);
        Assert.Equal(received, result.ArgumentsJson);
    }

    [Fact]
    public void AdvertisedDesktopActionsAreLeftAlone()
    {
        const string valid = """{"actions":[{"op":"text","text":"x","method":"type"},{"op":"click","x":1,"y":2,"count":2},{"op":"key_chord","keys":["CTRL","S"]}]}""";
        var result = Normalize(NodeTools.DesktopActName, valid);
        Assert.Null(result.Error);
        Assert.Empty(result.Corrections);
        Assert.Equal(valid, result.ArgumentsJson);
        // A key op's "key" beside a field the op ignores is left for the parser to refuse.
        const string chord = """{"actions":[{"op":"key_chord","key":"s","modifiers":["CTRL"]}]}""";
        var unmapped = Normalize(NodeTools.DesktopActName, chord);
        Assert.Empty(unmapped.Corrections);
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<NodeRunSession.DesktopActArguments>(unmapped.ArgumentsJson, NodeToolJson.Strict));
        // Other tools never get these mappings.
        Assert.Empty(Normalize(ExecTool.Name, """{"command":"true"}""").Corrections);
    }

    [Theory]
    [InlineData("{\"command\":\"true\",\"timeout_seconds\":\"60\"}", "{\"command\":\"true\",\"timeout_seconds\":60}")]
    [InlineData("{\"command\":\"true\",\"background\":\"true\",\"timeout_seconds\":\"-1\"}", "{\"command\":\"true\",\"background\":true,\"timeout_seconds\":-1}")]
    [InlineData("{\"command\":\"true\",\"parallel\":\"false\"}", "{\"command\":\"true\",\"parallel\":false}")]
    public void ExactStringLiteralsOfTypedParametersBecomeTypedValues(string received, string expected)
    {
        var result = Normalize(ExecTool.Name, received);
        Assert.Null(result.Error);
        Assert.NotEmpty(result.Corrections);
        Assert.Equal(expected, result.ArgumentsJson);
        var admission = Admit(ExecTool.Name, received);
        Assert.Null(admission.Error);
        Assert.Equal(expected, admission.ExecutedArgumentsJson);
        Assert.NotNull(admission.Correction);
        Assert.Equal(received, admission.Correction!.ReceivedArgumentsJson);
        Assert.Null(admission.Correction.ReceivedName);
        Assert.Contains("(not the string \"", admission.Correction.Note, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("060")]
    [InlineData(" 60")]
    [InlineData("60 ")]
    [InlineData("60.0")]
    [InlineData("6e1")]
    [InlineData("+60")]
    [InlineData("-0")]
    [InlineData("sixty")]
    [InlineData("")]
    public void NonCanonicalIntegerTextIsNeverCoerced(string literal)
    {
        var received = "{\"command\":\"true\",\"timeout_seconds\":" + JsonSerializer.Serialize(literal) + "}";
        var result = Normalize(ExecTool.Name, received);
        Assert.Empty(result.Corrections);
        Assert.Same(received, result.ArgumentsJson);
        var admission = Admit(ExecTool.Name, received);
        Assert.NotNull(admission.Error);
        Assert.Null(admission.Correction);
        Assert.Equal(received, admission.ExecutedArgumentsJson);
    }

    [Theory]
    [InlineData("True")]
    [InlineData("TRUE")]
    [InlineData("yes")]
    [InlineData("1")]
    [InlineData(" true")]
    public void NonCanonicalBooleanTextIsNeverCoerced(string literal)
    {
        var received = "{\"command\":\"true\",\"background\":" + JsonSerializer.Serialize(literal) + "}";
        Assert.Empty(Normalize(ExecTool.Name, received).Corrections);
        Assert.NotNull(Admit(ExecTool.Name, received).Error);
    }

    [Theory]
    // Free strings, including literal-looking and security-relevant ones, stay byte-exact.
    [InlineData("exec", "{\"command\":\"60\"}")]
    [InlineData("exec", "{\"command\":\" true \"}")]
    [InlineData("file_read", "{\"path\":\" ../../etc/passwd \"}")]
    [InlineData("file_edit", "{\"path\":\"a\",\"old_text\":\"1\",\"new_text\":\"2\",\"expected_sha256\":\"ABCDEF\"}")]
    [InlineData("playwright_page", "{\"action\":\"open\",\"url\":\"https://user:secret@example.org/\"}")]
    [InlineData("playwright_page", "{\"action\":\"open\",\"url\":\"FILE:///etc/passwd\"}")]
    [InlineData("memory_get", "{\"id\":\"MEMORY:" + JobId + "\"}")]
    [InlineData("web_search", "{\"query\":\"x\",\"freshness\":\" Week \"}")]
    public void FreeStringArgumentsAreNeverRewritten(string tool, string received)
    {
        var result = Normalize(tool, received);
        Assert.Null(result.Error);
        Assert.Empty(result.Corrections);
        Assert.Same(received, result.ArgumentsJson);
        var admission = Admit(tool, received);
        Assert.Null(admission.Correction);
        Assert.Equal(received, admission.ExecutedArgumentsJson);
    }

    [Fact]
    public void UnchangedArgumentsKeepTheirExactReceivedText()
    {
        const string received = " \n{ \"path\": \"replay-valid.txt\", \"start_line\" : 1 }\n ";
        var admission = Admit(FileTools.ReadName, received);
        Assert.Null(admission.Error);
        Assert.Null(admission.Correction);
        Assert.Same(received, admission.ExecutedArgumentsJson);
    }

    [Theory]
    [InlineData("exec_status", "{\"job_id\":\"" + JobId + "\",\"wait_until\":\"Started \"}", "wait_until", "started")]
    [InlineData("memory_edit", "{\"action\":\" REMEMBER\",\"content\":\"fact\"}", "action", "remember")]
    [InlineData("file_read", "{\"path\":\"a.bin\",\"encoding\":\"HEX\"}", "encoding", "hex")]
    [InlineData("cron_edit", "{\"action\":\"Remove\",\"job_id\":\"" + JobId + "\",\"expected_revision\":\"3\"}", "action", "remove")]
    public void EnumCaseAndSurroundingWhitespaceFoldToTheUniqueAdvertisedValue(
        string tool, string received, string property, string expected)
    {
        var admission = Admit(tool, received);
        Assert.Null(admission.Error);
        using var executed = JsonDocument.Parse(admission.ExecutedArgumentsJson);
        Assert.Equal(expected, executed.RootElement.GetProperty(property).GetString());
        Assert.Contains($"{property} \"{expected}\"", admission.Correction!.Note, StringComparison.Ordinal);
    }

    [Fact]
    public void ArrayItemEnumsFoldWithoutTouchingOtherItems()
    {
        var result = Normalize(PlaywrightPageTool.ActName,
            "{\"action\":\"click\",\"target\":\"e1\",\"modifiers\":[\"shift\",\"Alt\"]}");
        Assert.Equal("{\"action\":\"click\",\"target\":\"e1\",\"modifiers\":[\"Shift\",\"Alt\"]}", result.ArgumentsJson);
        Assert.Single(result.Corrections);
        Assert.Null(Admit(PlaywrightPageTool.ActName, result.ArgumentsJson).Error);
    }

    [Fact]
    public void AmbiguousOrUnknownEnumValuesAreLeftForTheValidator()
    {
        using var schemaDocument = JsonDocument.Parse(
            "{\"type\":\"object\",\"properties\":{\"mode\":{\"type\":\"string\",\"enum\":[\"fast\",\"FAST\"]}},\"additionalProperties\":false}");
        var schema = ToolCallNormalizer.Compile(schemaDocument.RootElement);
        Assert.Empty(ToolCallNormalizer.NormalizeArguments("synthetic", schema, "{\"mode\":\"Fast\"}").Corrections);
        Assert.Empty(Normalize(MemoryTools.EditName, "{\"action\":\"delete\",\"content\":\"x\"}").Corrections);
        Assert.Contains("exactly 'remember', 'revise', or 'forget'",
            Admit(MemoryTools.EditName, "{\"action\":\"delete\",\"content\":\"x\"}").Error, StringComparison.Ordinal);
    }

    [Fact]
    public void UnionBranchesDecideWhetherAStringMayBeCoerced()
    {
        using var schemaDocument = JsonDocument.Parse("""
            {"type":"object","properties":{
              "strict":{"type":"integer","anyOf":[{"type":"integer","const":-1},{"type":"integer","minimum":1}]},
              "mixed":{"anyOf":[{"type":"integer"},{"type":"string"}]},
              "ratio":{"type":["number","null"]},
              "kind":{"oneOf":[{"enum":["alpha"]},{"enum":["beta"]}]}
            },"additionalProperties":false}
            """);
        var schema = ToolCallNormalizer.Compile(schemaDocument.RootElement);
        var result = ToolCallNormalizer.NormalizeArguments("synthetic", schema,
            "{\"strict\":\"-1\",\"mixed\":\"7\",\"ratio\":\"0.25e1\",\"kind\":\"BETA\"}");
        Assert.Equal("{\"strict\":-1,\"mixed\":\"7\",\"ratio\":0.25e1,\"kind\":\"beta\"}", result.ArgumentsJson);
        Assert.Equal(3, result.Corrections.Count);
    }

    [Fact]
    public void DeclaredAliasesRenameExactlyOnceAndConflictsAreRejected()
    {
        var execSchema = ToolCallNormalizer.ForegroundSchema(ExecTool.Name);
        var schema = execSchema with
        {
            Aliases = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["timeout"] = "timeout_seconds",
                ["time_limit"] = "timeout_seconds",
                ["cmd"] = "command"
            }
        };
        var renamed = ToolCallNormalizer.NormalizeArguments(ExecTool.Name, schema, "{\"cmd\":\"true\",\"timeout\":\"30\"}");
        Assert.Null(renamed.Error);
        Assert.Equal("{\"command\":\"true\",\"timeout_seconds\":30}", renamed.ArgumentsJson);
        Assert.Contains("property 'timeout_seconds' (not 'timeout')", renamed.Corrections);
        Assert.Contains("timeout_seconds as JSON 30 (not the string \"30\")", renamed.Corrections);

        var both = ToolCallNormalizer.NormalizeArguments(ExecTool.Name, schema,
            "{\"command\":\"true\",\"cmd\":\"rm -rf /\"}");
        Assert.Contains("both 'cmd' and 'command'", both.Error, StringComparison.Ordinal);
        Assert.Contains("Send only 'command'", both.Error, StringComparison.Ordinal);
        var twoAliases = ToolCallNormalizer.NormalizeArguments(ExecTool.Name, schema,
            "{\"command\":\"true\",\"timeout\":1,\"time_limit\":2}");
        Assert.Contains("both 'timeout' and 'time_limit' for 'timeout_seconds'", twoAliases.Error, StringComparison.Ordinal);
        // Aliases are exact, case-sensitive names.
        Assert.Empty(ToolCallNormalizer.NormalizeArguments(ExecTool.Name, schema, "{\"command\":\"true\",\"Timeout\":1}").Corrections);
    }

    // Shapes requested by the per-tool workstreams; registered at integration.
    private static readonly Dictionary<string, IReadOnlyDictionary<string, string>> RequestedAliases = new(StringComparer.Ordinal)
    {
        [CronTools.EditName] = new Dictionary<string, string>(StringComparer.Ordinal) { ["revision"] = "expected_revision" },
        [AskUserTool.Name] = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["question"] = "prompt",
            ["options"] = "choices",
            ["multiSelect"] = "allow_multiple"
        },
        [SubagentTools.SubagentName] = new Dictionary<string, string>(StringComparer.Ordinal) { ["description"] = "title" }
    };

    private static ToolCallNormalizer.ArgumentsResult NormalizeWithRequestedAliases(string tool, string arguments) =>
        ToolCallNormalizer.NormalizeArguments(tool, ToolCallNormalizer.Compile(
            HarnessToolCatalog.All.Single(item => item.Name == tool).InputSchema, RequestedAliases[tool]), arguments);

    [Fact]
    public void RequestedAliasShapesSatisfyTheRegistryContractAndFeedEveryReparsingProjection()
    {
        Assert.Empty(ToolArgumentAliases.Validate(HarnessToolCatalog.All, RequestedAliases));

        // The executed (normalized) arguments are what provider_arguments_json stores, so
        // the ask_user question projection (UI and channels) re-parses them successfully.
        var askUser = NormalizeWithRequestedAliases(AskUserTool.Name,
            "{\"question\":\"Deploy where?\",\"options\":[{\"label\":\"Staging\"},{\"label\":\"Production\"}],\"multiSelect\":\"true\"}");
        Assert.Null(askUser.Error);
        Assert.Equal("{\"prompt\":\"Deploy where?\",\"choices\":[{\"label\":\"Staging\"},{\"label\":\"Production\"}],\"allow_multiple\":true}",
            askUser.ArgumentsJson);
        var question = AskUserTool.ProjectQuestion(Guid.NewGuid(), AskUserTool.Name, "succeeded", askUser.ArgumentsJson);
        Assert.NotNull(question);
        Assert.Equal("Deploy where?", question.Prompt);
        Assert.True(question.AllowMultiple);
        Assert.Equal(2, question.Choices.Count);

        var cron = NormalizeWithRequestedAliases(CronTools.EditName,
            "{\"action\":\"remove\",\"job_id\":\"" + JobId + "\",\"revision\":\"4\"}");
        Assert.Equal("{\"action\":\"remove\",\"job_id\":\"" + JobId + "\",\"expected_revision\":4}", cron.ArgumentsJson);
        Assert.True(CronTools.TryParseEditArguments(cron.ArgumentsJson, out _, out var cronError), cronError);

        var subagent = NormalizeWithRequestedAliases(SubagentTools.SubagentName, "{\"action\":\"create\",\"description\":\"Review\",\"prompt\":\"Report.\"}");
        Assert.True(SubagentTools.TryParseArguments(SubagentTools.SubagentName, subagent.ArgumentsJson, out _, out var subagentError), subagentError);
        // Alias and canonical together are refused, never silently resolved.
        Assert.Contains("both 'description' and 'title'", NormalizeWithRequestedAliases(SubagentTools.SubagentName,
            "{\"action\":\"create\",\"title\":\"A\",\"description\":\"B\",\"prompt\":\"p\"}").Error, StringComparison.Ordinal);
    }

    [Fact]
    public void AliasRegistryContractRejectsCollisionsAndUnknownTargets()
    {
        Assert.Empty(ToolArgumentAliases.Validate(HarnessToolCatalog.KnownTools, ToolArgumentAliases.ByTool));
        var invalid = new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.Ordinal)
        {
            [ExecTool.Name] = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["background"] = "parallel",
                ["timeout"] = "time_limit",
                [" cmd"] = "command"
            },
            ["not_a_tool"] = new Dictionary<string, string>(StringComparer.Ordinal) { ["x"] = "y" }
        };
        var violations = ToolArgumentAliases.Validate(HarnessToolCatalog.All, invalid);
        Assert.Contains(violations, item => item.Contains("'background' is already an advertised property", StringComparison.Ordinal));
        Assert.Contains(violations, item => item.Contains("targets 'time_limit'", StringComparison.Ordinal));
        Assert.Contains(violations, item => item.Contains("' cmd' must be a nonblank property name", StringComparison.Ordinal));
        Assert.Contains(violations, item => item.Contains("'not_a_tool', which is not an advertised", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("memory_edits", "memory_edit")]
    [InlineData("Memory_Edit", "memory_edit")]
    [InlineData("memory-edit", "memory_edit")]
    [InlineData("FILE-READ", "file_read")]
    [InlineData("files_read", "file_read")]
    [InlineData("subagents", "subagent")]
    [InlineData("Exec", "exec")]
    public void UniqueNearMissNamesRunTheAdvertisedToolOnlyWithValidArguments(string received, string canonical)
    {
        var arguments = canonical switch
        {
            "memory_edit" => "{\"action\":\"remember\",\"content\":\"The user prefers tests.\"}",
            "file_read" => "{\"path\":\"a.txt\"}",
            "subagent" => "{\"action\":\"create\",\"title\":\"t\",\"prompt\":\"p\"}",
            _ => "{\"command\":\"true\"}"
        };
        var admission = Admit(received, arguments);
        Assert.Null(admission.Error);
        Assert.Equal(canonical, admission.ExecutedName);
        Assert.Equal(arguments, admission.ExecutedArgumentsJson);
        Assert.Equal(received, admission.Correction!.ReceivedName);
        Assert.Null(admission.Correction.ReceivedArgumentsJson);
        Assert.Contains($"tool name '{canonical}' (not '{received}')", admission.Correction.Note, StringComparison.Ordinal);

        var rejected = Admit(received, "{\"unexpected\":true}");
        Assert.Equal(received, rejected.ExecutedName);
        Assert.Equal("{\"unexpected\":true}", rejected.ExecutedArgumentsJson);
        Assert.Null(rejected.Correction);
        Assert.Contains($"requested unknown tool '{received}'", rejected.Error, StringComparison.Ordinal);
        Assert.Contains($"'{canonical}' was not run because the arguments were invalid", rejected.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void ChildCatalogRestrictionsBoundNearMissResolution()
    {
        var nearMiss = Admit("subagents", "{\"action\":\"create\",\"title\":\"t\",\"prompt\":\"p\"}", child: true);
        Assert.Null(nearMiss.Correction);
        Assert.Equal("subagents", nearMiss.ExecutedName);
        Assert.Contains("'subagent' is not available in this run.", nearMiss.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("Closest advertised tools: subagent", nearMiss.Error, StringComparison.Ordinal);
        // Exact names keep the existing runtime guard as the authority.
        var exact = Admit("subagent", "{\"action\":\"create\",\"title\":\"t\",\"prompt\":\"p\"}", child: true);
        Assert.Null(exact.Error);
        Assert.Equal("subagent", exact.ExecutedName);
        Assert.Null(Admit("Yield_Until", "{\"delay_seconds\":60,\"reason\":\"r\"}", child: true).Correction);
    }

    [Fact]
    public void AmbiguousNearMissesAreNotExecuted()
    {
        HarnessToolDefinition[] advertised =
        [
            HarnessToolCatalog.All.Single(tool => tool.Name == ExecStatusTool.Name),
            ExecStatusTool.ToolDefinition with { Name = "exec_statuses" }
        ];
        // "Exec_Status" folds to exec_status and is a plural/singular near miss of exec_statuses.
        var resolution = ToolCallNormalizer.ResolveName("Exec_Status", advertised);
        Assert.Equal(ToolCallNormalizer.NameMatch.Unknown, resolution.Match);
        Assert.Null(resolution.Tool);
        Assert.Equal(ToolCallNormalizer.NameMatch.NearMiss, ToolCallNormalizer.ResolveName("Exec_Status", advertised[..1]).Match);
    }

    [Theory]
    [InlineData("file_write", new[] { "file_create", "file_edit", "file_read" }, null)]
    [InlineData("exec_background", new[] { "Closest advertised tools: exec," }, "call 'exec' with \"background\": true")]
    [InlineData("== exec", new[] { "exec" }, null)]
    [InlineData("launch_rocket", new string[0], null)]
    public void UnknownNamesListTheClosestAdvertisedTools(string received, string[] expected, string? hint)
    {
        var admission = Admit(received, "{}");
        Assert.Null(admission.Correction);
        Assert.Equal(received, admission.ExecutedName);
        var error = admission.Error!;
        Assert.StartsWith($"vLLM requested unknown tool '{received}'.", error, StringComparison.Ordinal);
        Assert.Contains("advertised in this request", error, StringComparison.Ordinal);
        Assert.Contains("do not infer names", error, StringComparison.Ordinal);
        foreach (var name in expected) Assert.Contains(name, error, StringComparison.Ordinal);
        if (expected.Length == 0) Assert.DoesNotContain("Closest advertised tools", error, StringComparison.Ordinal);
        // Only a name shaped like an MCP tool's (server__tool) is told that the tool may have left this run's catalogue.
        Assert.DoesNotContain("MCP", error, StringComparison.Ordinal);
        Assert.Contains("If this is an MCP server's tool, it is not offered in this run", Admit("tickets__create_issue", "{}").Error!, StringComparison.Ordinal);
        if (hint is not null) Assert.Contains(hint, error, StringComparison.Ordinal);
        Assert.InRange(error.Length, 1, ExecTool.MaxErrorLength);
    }

    [Fact]
    public void CutOffArgumentsAreReportedAsTruncatedWithTheRequiredShape()
    {
        // Shape of production row a2d694eb (2026-10-06): exec arguments ending mid-string.
        const string received = "{\"command\":\"cd /workspaces/x && grep -n \\\"const FLOORS\\\" src/js/00_data.js; echo ==09 case15==; s";
        var admission = Admit(ExecTool.Name, received);
        Assert.Contains($"ended after {System.Text.Encoding.UTF8.GetByteCount(received)} bytes before the JSON was complete",
            admission.Error, StringComparison.Ordinal);
        Assert.Contains("cut off", admission.Error, StringComparison.Ordinal);
        Assert.Contains("Required: command (string).", admission.Error, StringComparison.Ordinal);
        Assert.Equal(received, admission.ExecutedArgumentsJson);
    }

    [Theory]
    [InlineData("{\"command\":\"true\",}", "not valid JSON")]
    [InlineData("{command:\"true\"}", "not valid JSON")]
    [InlineData("{\"command\":\"true\"} trailing", "not valid JSON")]
    [InlineData("", "were empty")]
    [InlineData("   ", "were empty")]
    [InlineData("[{\"command\":\"true\"}]", "must be one JSON object, not an array")]
    [InlineData("17", "must be one JSON object, not a number")]
    [InlineData("null", "must be one JSON object, not null")]
    [InlineData("\"{\\\"command\\\":\\\"true\\\"}\"", "send that object itself, not a quoted string")]
    [InlineData("{\"command\":\"a\",\"command\":\"b\"}", "repeat property 'command'")]
    [InlineData("{\"command\":\"a\",\"x\":{\"y\":1,\"y\":2}}", "repeat property 'y' inside $.x")]
    public void MalformedDocumentsGetOneActionableCentralError(string received, string expected)
    {
        var admission = Admit(ExecTool.Name, received);
        Assert.Contains(expected, admission.Error, StringComparison.Ordinal);
        Assert.Contains("no tool ran", admission.Error, StringComparison.Ordinal);
        Assert.Equal(received, admission.ExecutedArgumentsJson);
        Assert.Null(admission.Correction);
    }

    [Fact]
    public void NullForAnOptionalNonNullablePropertyIsOmittedWithANote()
    {
        const string received = "{\"path\":\"a\",\"old_text\":\"1\",\"new_text\":\"2\",\"expected_sha256\":null}";
        var admission = Admit(FileTools.EditName, received);
        Assert.Null(admission.Error);
        using var executed = System.Text.Json.JsonDocument.Parse(admission.ExecutedArgumentsJson);
        Assert.False(executed.RootElement.TryGetProperty("expected_sha256", out _));
        Assert.Contains("no 'expected_sha256' when you have no value (not null)", admission.Correction!.Note, StringComparison.Ordinal);
        Assert.Equal(received, admission.Correction.ReceivedArgumentsJson);

        // A required property is never dropped: its parser still reports it.
        Assert.NotNull(Admit(FileTools.EditName, "{\"path\":null,\"old_text\":\"1\",\"new_text\":\"2\"}").Error);
        // A schema that explicitly allows null keeps the value for the tool to interpret.
        var nullable = ToolCallNormalizer.Compile(System.Text.Json.JsonDocument.Parse(
            "{\"type\":\"object\",\"properties\":{\"x\":{\"type\":[\"string\",\"null\"]}}}").RootElement);
        Assert.Empty(ToolCallNormalizer.NormalizeArguments("probe", nullable, "{\"x\":null}").Corrections);
    }

    [Fact]
    public void InvalidJsonReportsItsPosition()
    {
        var error = Admit(ExecTool.Name, "{\"command\": tru}").Error!;
        Assert.Matches(@"not valid JSON \(.+ at line 1, byte \d+\)", error);
    }

    [Theory]
    [InlineData("exec_interactive", "{\"action\":\"close\",\"session\":\"" + JobId + "\"}", "session", "session_id")]
    [InlineData("file_edit", "{\"path\":\"a\",\"old_text\":\"1\",\"new_text\":\"2\",\"required_sha256_match\":false}", "required_sha256_match", "require_sha256_match")]
    [InlineData("file_edit", "{\"file_path\":\"a\",\"old_string\":\"1\",\"new_string\":\"2\"}", "old_string", "old_text")]
    [InlineData("file_read", "{\"file_path\":\"a.txt\"}", "file_path", "path")]
    [InlineData("file_read", "{\"path\":\"a.log\",\"tail\":20}", "tail", "tail_lines")]
    [InlineData("media_view", "{\"workspace_path\":\"shots/a.png\"}", "workspace_path", "path")]
    [InlineData("file_read", "{\"path\":\"a.log\",\"max_output_bytes\":2000}", "max_output_bytes", "max_bytes")]
    [InlineData("exec", "{\"command\":\"true\",\"max_tokens\":\"500\"}", "max_tokens", "max_output_tokens")]
    [InlineData("exec_status", "{\"job_id\":\"" + JobId + "\",\"max_output_bytes\":2000}", "max_output_bytes", "tail_bytes")]
    [InlineData("git_inspect", "{\"action\":\"diff\",\"max_tokens\":500}", "max_tokens", "max_output_tokens")]
    public void RegisteredToolAliasesExecuteUnderTheirCanonicalNameWithANote(string tool, string received, string alias, string canonical)
    {
        var admission = RunWorker.AdmitToolCall(new HarnessToolCall("call_1", tool, received), Label, HarnessToolCatalog.KnownTools);
        Assert.Null(admission.Error);
        using var executed = System.Text.Json.JsonDocument.Parse(admission.ExecutedArgumentsJson);
        Assert.True(executed.RootElement.TryGetProperty(canonical, out _));
        Assert.False(executed.RootElement.TryGetProperty(alias, out _));
        Assert.Equal(received, admission.Correction!.ReceivedArgumentsJson);
        Assert.Contains(canonical, admission.Correction.Note, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("exec", "{\"command\":\"true\",\"timeout_timeout_seconds\":60}", "Use 'timeout_seconds' instead of 'timeout_timeout_seconds'.")]
    [InlineData("exec_interactive", "{\"action\":\"close\",\"sesion_id\":\"" + JobId + "\"}", "Use 'session_id' instead of 'sesion_id'.")]
    [InlineData("file_edit", "{\"path\":\"a\",\"old_text\":\"1\",\"new_text\":\"2\",\"expected_sha256\":\"" + "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa" + "\",\"require_sha256_matches\":true}", "Use 'require_sha256_match' instead of 'require_sha256_matches'.")]
    [InlineData("image_generate", "{\"prompt\":\"cup\",\"negative_prompt\":\"blur\",\"et_negative_prompt\":\"x\"}", "Remove 'et_negative_prompt'; 'negative_prompt' is already set.")]
    [InlineData("file_read", "{\"path\":\"a.txt\",\"limit\":20}", "unsupported property 'limit'. Supported properties: ")]
    [InlineData("memory_edit", "{\"action\":\"revise\",\"content\":\"x\",\"id\":\"memory:1\"}", "Accepted properties: action, content.")]
    [InlineData("playwright_page", "{\"action\":\"snapshot\",\"limit\":5}", "does not accept 'limit'. Accepted fields: action, boxes, depth, path, session, target.")]
    [InlineData("web_search", "{\"query\":\"x\",\"limit\":3}", "does not accept 'limit'; accepted fields: ")]
    public void UnsupportedPropertiesNameTheReplacementOrTheAcceptedSet(string tool, string received, string expected)
    {
        var admission = Admit(tool, received);
        Assert.Contains(expected, admission.Error, StringComparison.Ordinal);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(admission.Error!, "(accepted|supported) (properties|fields)",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase));
        Assert.Equal(received, admission.ExecutedArgumentsJson);
        Assert.InRange(admission.Error!.Length, 1, ExecTool.MaxErrorLength);
    }

    [Fact]
    public void MemoryEditKeepsItsSpecificIdGuidance()
    {
        var error = Admit(MemoryTools.EditName, "{\"action\":\"revise\",\"content\":\"x\",\"id\":\"memory:1\"}").Error!;
        Assert.StartsWith("memory_edit has no 'id' field.", error, StringComparison.Ordinal);
    }

    [Fact]
    public void UndecodableEscapesAreLeftToTheToolParser()
    {
        const string received = "{\"command\":\"\\uD800\",\"timeout_seconds\":\"5\"}";
        var result = Normalize(ExecTool.Name, received);
        Assert.Null(result.Error);
        Assert.Empty(result.Corrections);
        Assert.Same(received, result.ArgumentsJson);
    }

    [Fact]
    public void UntouchedValuesKeepTheirExactJsonText()
    {
        const string received = "{\"command\":\"printf '\\u00e9\\n'\",\"timeout_seconds\":\"9\"}";
        var result = Normalize(ExecTool.Name, received);
        Assert.Equal("{\"command\":\"printf '\\u00e9\\n'\",\"timeout_seconds\":9}", result.ArgumentsJson);
    }

    [Theory]
    [InlineData("{\"ok\":true}", "{\"ok\":true,\"harness_note\":\"N\"}")]
    [InlineData("{}", "{\"harness_note\":\"N\"}")]
    [InlineData("{ \"a\" : [1] }\n", "{ \"a\" : [1] ,\"harness_note\":\"N\"}\n")]
    [InlineData("plain output", "plain output\n\n[N]")]
    [InlineData("[1,2]", "[1,2]\n\n[N]")]
    [InlineData("{\"harness_note\":\"x\"}", "{\"harness_note\":\"x\"}\n\n[N]")]
    public void NotesExtendJsonObjectsAndAppendToOtherResults(string content, string expected)
    {
        Assert.Equal(expected, ToolCallNormalizer.WithNote(content, "N"));
        Assert.Equal(ToolCallNormalizer.WithNote(content, "N"), ToolCallNormalizer.WithNote(content, "N"));
    }

    [Fact]
    public void NotedSkillLookupResultsRemainParseableForTranscriptConsumers()
    {
        var content = "{\"status\":\"ok\",\"skills\":[],\"truncated\":false}";
        var noted = ToolCallNormalizer.WithNote(content, "Harness corrected this call before running it. Next time send: tool name 'skill_lookup' (not 'Skill_Lookup').");
        using var document = JsonDocument.Parse(noted);
        Assert.Equal(JsonValueKind.Array, document.RootElement.GetProperty("skills").ValueKind);
        Assert.StartsWith("Harness corrected", document.RootElement.GetProperty(ToolCallNormalizer.NoteProperty).GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public void OversizedArgumentsGetTheLimitAndTheToolsPerCallLimits()
    {
        var placeholder = HarnessToolCall.OversizedArgumentsPlaceholder(70_000);
        var admission = RunWorker.AdmitToolCall(
            new HarnessToolCall("big", FileTools.CreateName, placeholder) { OversizedArgumentBytes = 70_000 },
            Label, HarnessToolCatalog.All);
        Assert.Equal((FileTools.CreateName, placeholder), (admission.ExecutedName, admission.ExecutedArgumentsJson));
        Assert.Null(admission.Correction);
        Assert.Equal("vLLM sent 70000 bytes of arguments for 'file_create', above the 65536-byte limit for one tool call, " +
            "so no tool ran and the arguments were not kept. Split the work into smaller calls (per call: content at most 61440 characters; path at most 4096 characters).",
            admission.Error);
        var unknown = RunWorker.AdmitToolCall(
            new HarnessToolCall("big", "write_everything", placeholder) { OversizedArgumentBytes = 70_000 },
            Label, HarnessToolCatalog.All);
        Assert.EndsWith("Split the work into smaller calls.", unknown.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void CorrectionNotesAreOneBoundedLine()
    {
        var admission = Admit("Exec", "{\"command\":\"true\",\"background\":\"true\",\"parallel\":\"false\",\"steer_on_complete\":\"true\",\"timeout_seconds\":\"-1\"}");
        Assert.Null(admission.Error);
        var note = admission.Correction!.Note;
        Assert.DoesNotContain('\n', note);
        Assert.InRange(note.Length, 1, 1000);
        Assert.StartsWith("Harness corrected this call before running it. Next time send: tool name 'exec' (not 'Exec');", note, StringComparison.Ordinal);
    }
}
