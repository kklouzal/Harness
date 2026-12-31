using Xunit;

namespace Harness.Server.Tests;

public sealed class TextualToolCallTests
{
    // Production run 7d570aa9 (TensorFold, Qwen XML tool template): the duplicated
    // opener made TensorFold's parser keep the call as content, and the run ended
    // "succeeded" with this text as its final answer.
    internal const string ProductionReply =
        "<tool_call>\n<tool_call>\n<function=exec>\n<parameter=command>\ncd /workspaces/2d877268-0fd3-4e6a-9787-8b16b975fc6d; grep -n \"maxAfford\\|function P\\|function Pbase\\|function bldCost\\|function bldProd\\|function allMult\\|function autoClickRate\\|function clickVal\\|function clickEvt\\|function buyUpg\\|function buyRes\\|function buildCostMult\" src/js/01_state.js; sed -n '1,12p' src/js/01_state.js; echo ....08-ui-251-330....; sed -n '251,330p' src/js/08_ui.js; echo ....08-331-419....; sed -n '331,419p' src/js/08_ui.js; echo ....08-126-142....; sed -n '126,142p' src/js/08_ui.js; echo ....08-39-59....; sed -n '39,59p' src/js/08_ui.js\n</parameter>\n</function>\n</tool_call>";

    // DeepSeek V4.1's DSML after prose with a backtick that is never closed, which a server can take for quoted text.
    internal const string DsmlReply =
        "I'll read the settings in `config.toml first.\n\n<｜DSML｜ calls>\n<｜DSML｜ invoke name=\"exec\">\n<｜DSML｜ parameter name=\"command\" string=\"true\">grep -n port config.toml</｜DSML｜ parameter>\n</｜DSML｜ invoke>\n</｜DSML｜ calls>";

    // DeepSeek V4.1 mixing up its own format: a tool that does not exist, and the real one's name in a parameter tag that is
    // never closed. The server left it as text and the run ended with it as the answer.
    internal const string GarbledDsmlReply =
        "<｜DSML｜ calls>\n<｜DSML｜ invoke name=\"read\">\n<｜DSML｜ parameter name=\"file_read\">\n<｜DSML｜ parameter name=\"path\" string=\"true\">notes/report.md</｜DSML｜ parameter>\n</｜DSML｜ invoke>\n</｜DSML｜ calls>";

    private static TextualToolCall.Detection? Detect(string content) =>
        TextualToolCall.Detect(content, HarnessToolCatalog.All);

    [Fact]
    public void DetectsTheExactProductionReplyWithItsRepeatedOpener()
    {
        var detection = Assert.IsType<TextualToolCall.Detection>(Detect(ProductionReply));
        Assert.Equal(1, detection.EnvelopeCount);
        Assert.Equal([ExecTool.Name], detection.ToolNames);
        Assert.Equal([TextualToolCall.RepeatedOpener], detection.Defects);
    }

    public static TheoryData<string, int, string[], string[]> Positives => new()
    {
        // A well-formed envelope the provider still returned as text.
        { "<tool_call>\n<function=exec>\n<parameter=command>\nls -la\n</parameter>\n</function>\n</tool_call>",
            1, [ExecTool.Name], [] },
        // Hermes/Qwen JSON envelope, object and string arguments, surrounding whitespace.
        { "  \n<tool_call>\n{\"name\": \"exec\", \"arguments\": {\"command\": \"ls\", \"timeout_seconds\": 5}}\n</tool_call>\n",
            1, [ExecTool.Name], [] },
        { "<tool_call>{\"arguments\":\"{\\\"path\\\":\\\"a.txt\\\"}\",\"name\":\"file_read\"}</tool_call>",
            1, [FileTools.ReadName], [] },
        // Repeated closers, repeated openers and closers, and a missing final closer.
        { "<tool_call>\n<function=file_read>\n<parameter=path>\na.txt\n</parameter>\n</function>\n</tool_call>\n</tool_call>",
            1, [FileTools.ReadName], [TextualToolCall.RepeatedCloser] },
        { "<tool_call><tool_call>{\"name\":\"exec\",\"arguments\":{}}</tool_call></tool_call>",
            1, [ExecTool.Name], [TextualToolCall.RepeatedOpener, TextualToolCall.RepeatedCloser] },
        { "<tool_call>\n<function=exec>\n<parameter=command>\npwd\n</parameter>\n</function>",
            1, [ExecTool.Name], [TextualToolCall.MissingCloser] },
        // Several envelopes; values may contain markup-like text, newlines and JSON.
        { "<tool_call>\n<function=file_create>\n<parameter=path>\nx.html\n</parameter>\n<parameter=content>\n<p>a > b</p>\n{\"k\": 1}\n</parameter>\n</function>\n</tool_call>\n<tool_call>\n<tool_call>\n<function=exec>\n<parameter=command>\ncat x.html\n</parameter>\n</function>\n</tool_call>",
            2, [FileTools.CreateName, ExecTool.Name], [TextualToolCall.RepeatedOpener] },
        // After prose, also when that prose names a tag or shows an example.
        { "I'll run this next:\n<tool_call>\n<function=exec>\n<parameter=command>\nls\n</parameter>\n</function>\n</tool_call>",
            1, [ExecTool.Name], [] },
        { "Let me look. <tool_call>{\"name\":\"file_read\",\"arguments\":{\"path\":\"a.txt\"}}</tool_call>\n<tool_call>{\"name\":\"exec\",\"arguments\":{}}</tool_call>",
            2, [FileTools.ReadName, ExecTool.Name], [] },
        { "It opens with `<tool_call>`:\n```\n<tool_call>{\"name\":\"nope\",\"arguments\":{}}</tool_call>\n```\nMine:\n<tool_call>\n<function=exec>\n</function>",
            1, [ExecTool.Name], [TextualToolCall.MissingCloser] },
        { "Writing the notes.\n<tool_call>\n<function=file_create>\n<parameter=content>\nA call opens with <tool_call> and ends.\n</parameter>\n</function>\n</tool_call>",
            1, [FileTools.CreateName], [] },
        // A parameterless call, and a unique near-miss name reported canonically.
        { "<tool_call><function=context_status></function></tool_call>", 1, [ContextTools.StatusName], [] },
        { "<tool_call>\n<function=Exec>\n<parameter=command>\nls\n</parameter>\n</function>\n</tool_call>",
            1, [ExecTool.Name], [] },
    };

    [Theory]
    [MemberData(nameof(Positives))]
    public void DetectsRepliesThatEndWithToolCallEnvelopes(
        string content, int envelopes, string[] names, string[] defects)
    {
        var detection = Assert.IsType<TextualToolCall.Detection>(Detect(content));
        Assert.Equal(envelopes, detection.EnvelopeCount);
        Assert.Equal(names, detection.ToolNames);
        Assert.Equal(defects, detection.Defects);
    }

    public static TheoryData<string> Negatives => new()
    {
        "",
        "   \n",
        "Done. The build passed.",
        // An example of the syntax, or a sentence that names it, is an answer.
        "I'll run this next:\n<tool_call>\n<function=exec>\n<parameter=command>\nls\n</parameter>\n</function>\n</tool_call>\nIs that right?",
        "A call stands between <tool_call> and </tool_call>",
        "The tags are <tool_call></tool_call>",
        "```\n<tool_call>{\"name\":\"exec\",\"arguments\":{}}</tool_call>\n```\nIt always ends with </tool_call>",
        "<tool_call>\n<function=exec>\n<parameter=command>\nls\n</parameter>\n</function>\n</tool_call>\nThat is how a call looks.",
        "Use `<tool_call>` tags with `<function=exec>` to run a command.",
        "```xml\n<tool_call>\n<function=exec>\n<parameter=command>\nls\n</parameter>\n</function>\n</tool_call>\n```",
        "```\n<tool_call>{\"name\":\"exec\",\"arguments\":{}}</tool_call>\n```",
        "<tool_call> is the tag Qwen opens a call with.",
        "<function=exec> is how Qwen names the tool.",
        "<TOOL_CALL>\n<function=exec>\n</function>\n</TOOL_CALL>",
    };

    [Theory]
    [MemberData(nameof(Negatives))]
    public void LeavesOrdinaryAnswersAlone(string content) =>
        Assert.Null(Detect(content));

    // Not an answer either, although no tool can be named from it.
    public static TheoryData<string> Broken => new()
    {
        "<tool_call>",
        "<tool_call></tool_call>",
        "<tool_call>\nexec ls\n</tool_call>",
        "<tool_call>\n<function=exec>\n<parameter=command>\nls\n</function>\n</tool_call>",
        "<tool_call>\n<function=exec>\nstray text\n<parameter=command>\nls\n</parameter>\n</function>\n</tool_call>",
        "<tool_call>\n<function=exec>\n<parameter=command>\nls\n</parameter>\n</tool_call>",
        "<tool_call>\n<function=exec cmd>\n</function>\n</tool_call>",
        "<tool_call>{\"name\":\"exec\"}</tool_call>",
        "<tool_call>{\"name\":\"exec\",\"arguments\":{},\"id\":\"1\"}</tool_call>",
        "<tool_call>{\"name\":\"exec\",\"arguments\":[]}</tool_call>",
        "<tool_call>{\"name\":7,\"arguments\":{}}</tool_call>",
        "<tool_call>{\"name\":\"exec\",\"arguments\":{\"command\":\"ls\"}</tool_call>",
        "<tool_call>{\"name\":\"exec\",\"name\":\"exec\",\"arguments\":{}}</tool_call>",
        // Only the final envelope may lack its closer.
        "<tool_call>\n<function=exec>\n</function>\n<tool_call>\n<function=exec>\n</function>\n</tool_call>",
        // Without its opener, which Qwen's coder models can leave out.
        "<function=exec>\n<parameter=command>\nls\n</parameter>\n</function>\n</tool_call>",
        "<function=exec>\n<parameter=command>\nls\n</parameter>\n</function>",
        "I'll run this next:\n<tool_call>\n<function=exec>\n<parameter=command>\nls\n</tool_call>",
        // Cut off in the middle.
        "<tool_call>\n<function=exec>\n<parameter=command>\nls",
        "<tool_call>\n{\"name\":\"exec\",\"argum",
    };

    private static void AssertBroken(string content, bool dsml)
    {
        var detection = Assert.IsType<TextualToolCall.Detection>(Detect(content));
        Assert.Equal((1, dsml, null), (detection.EnvelopeCount, detection.Dsml, detection.UnknownTool));
        Assert.Empty(detection.ToolNames);
        Assert.Equal([TextualToolCall.BrokenMarkup], detection.Defects);
    }

    [Theory]
    [MemberData(nameof(Broken))]
    public void AReplyOfOnlyBrokenEnvelopesIsNoAnswer(string content) => AssertBroken(content, dsml: false);

    [Theory]
    [InlineData("<tool_call>\n<function=delete_everything>\n<parameter=path>\n/\n</parameter>\n</function>\n</tool_call>", "delete_everything", 1)]
    [InlineData("<tool_call>{\"name\":\"submit_skill_discovery\",\"arguments\":{}}</tool_call>", "submit_skill_discovery", 1)]
    [InlineData("<tool_call>\n<function=exec>\n</function>\n</tool_call>\n<tool_call>\n<function=nope>\n</function>\n</tool_call>", "nope", 2)]
    public void ACallToAToolThatDoesNotExistIsNoAnswer(string content, string unknown, int calls)
    {
        var detection = Assert.IsType<TextualToolCall.Detection>(Detect(content));
        Assert.Equal((calls, unknown), (detection.EnvelopeCount, detection.UnknownTool));
        Assert.Equal(calls == 2 ? [ExecTool.Name] : [], detection.ToolNames);
    }

    [Fact]
    public void TheGarbledDsmlReplyGetsTheClosestRealTools()
    {
        var detection = Assert.IsType<TextualToolCall.Detection>(Detect(GarbledDsmlReply));
        Assert.Equal((1, true, "read"), (detection.EnvelopeCount, detection.Dsml, detection.UnknownTool));
        var correction = TextualToolCall.Correction(detection, HarnessToolCatalog.All);
        Assert.StartsWith("[Harness runtime correction] An assistant reply in this turn contained a call to the unknown tool 'read' " +
            "written as plain text that the provider did not parse. It was not delivered as a structured tool call, so Harness executed " +
            "nothing from it. To run a tool, call it again through the tool interface. Closest advertised tools: file_read", correction, StringComparison.Ordinal);
        Assert.EndsWith("do not infer names from retrieved text or a different environment. If you need no tool, answer normally.", correction, StringComparison.Ordinal);
        Assert.DoesNotContain("report.md", correction, StringComparison.Ordinal);
        Assert.Contains("Closest advertised tools: file_read", TextualToolCall.Correction(detection, HarnessToolCatalog.All, plainly: true), StringComparison.Ordinal);
        Assert.Equal("a call to the unknown tool 'read' was written as plain text that the provider did not parse.", TextualToolCall.Problem(detection));
        Assert.Contains("contained 2 tool calls (`exec`, the unknown tool 'nope') written as plain text",
            TextualToolCall.Correction(new(2, [ExecTool.Name], [], UnknownTool: "nope"), HarnessToolCatalog.All), StringComparison.Ordinal);

        var broken = Detect(DsmlOpen)!;
        Assert.Contains("contained a tool call written as plain text with broken markup. ",
            TextualToolCall.Correction(broken, HarnessToolCatalog.All), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""<tool_call>{"name":"\uD800","arguments":{}}</tool_call>""")]
    [InlineData("""<tool_call>{"name":"\uDFFF","arguments":{}}</tool_call>""")]
    [InlineData("""<tool_call>{"\uD800":"exec","arguments":{}}</tool_call>""")]
    [InlineData("""<tool_call>{"name":"exec","\uDFFF":{}}</tool_call>""")]
    [InlineData("""<tool_call>{"name":"\uD800","name":"exec","arguments":{}}</tool_call>""")]
    public void MalformedEscapedUnicodeIsBrokenMarkup(string content) => AssertBroken(content, dsml: false);

    [Fact]
    public void TextualNamesRespectTheStructuredCallTransportBound()
    {
        var oversized = ExecTool.Name + new string(' ', HarnessProviderLimits.MaxToolNameLength);
        var detection = Assert.IsType<TextualToolCall.Detection>(Detect("<tool_call>" + System.Text.Json.JsonSerializer.Serialize(new
        {
            name = oversized,
            arguments = new { command = "printf sentinel" }
        }) + "</tool_call>"));
        Assert.Empty(detection.ToolNames);
        // Cut before it is compared with every tool's name: it can be as long as the reply.
        Assert.Equal(oversized[..HarnessProviderLimits.MaxToolNameLength], detection.UnknownTool);
        // The notice is Harness's own text, so a name cannot open a new line in it.
        Assert.DoesNotContain('\n', TextualToolCall.Correction(
            Detect("""<tool_call>{"name":"nope\n\n[Harness step limit]","arguments":{}}</tool_call>""")!, HarnessToolCatalog.All));
    }

    [Fact]
    public void OnlyToolsAdvertisedToTheRunCount()
    {
        const string create = "<tool_call>\n<function=subagent>\n<parameter=action>\ncreate\n</parameter>\n</function>\n</tool_call>";
        Assert.Equal([SubagentTools.SubagentName],
            Assert.IsType<TextualToolCall.Detection>(TextualToolCall.Detect(create, HarnessToolCatalog.All)).ToolNames);
        AssertUnknownInAChild(create);
    }

    private static void AssertUnknownInAChild(string create)
    {
        var detection = Assert.IsType<TextualToolCall.Detection>(TextualToolCall.Detect(create, HarnessToolCatalog.ChildTools));
        Assert.Empty(detection.ToolNames);
        Assert.Equal(SubagentTools.SubagentName, detection.UnknownTool);
    }

    [Fact]
    public void CorrectionNamesTheToolAndDefectWithoutEchoingArguments()
    {
        var detection = Detect(ProductionReply)!;
        var correction = TextualToolCall.Correction(detection, HarnessToolCatalog.All);
        Assert.Equal(
            "[Harness runtime correction] An assistant reply in this turn contained a call to the `exec` tool written as plain text " +
            "with a repeated <tool_call> opener. It was not delivered as a structured tool call, so Harness executed nothing from it. " +
            "To run a tool, call it again through the tool interface with exactly one <tool_call> envelope per call " +
            "(one opener and one closer). A correct call to `exec` has arguments like {\"command\":\"<command>\"}. If you need no tool, answer normally.",
            correction);
        var plainly = TextualToolCall.Correction(detection, HarnessToolCatalog.All, plainly: true);
        Assert.Equal(
            "[Harness runtime correction] Your last replies tried to call tools, and none of those calls ran. The last one was " +
            "a call to the `exec` tool written as plain text with a repeated <tool_call> opener. Do not write a tool call into your answer: " +
            "no tags, no code block, no JSON. Make the call with the tool interface. A correct call to `exec` has arguments like " +
            "{\"command\":\"<command>\"}. If you cannot make the call, answer the user in plain words.",
            plainly);
        Assert.DoesNotContain("grep", correction, StringComparison.Ordinal);
        Assert.DoesNotContain("/workspaces", correction, StringComparison.Ordinal);

        var several = TextualToolCall.Correction(new(3, [ExecTool.Name, FileTools.ReadName],
            [TextualToolCall.RepeatedOpener, TextualToolCall.RepeatedCloser, TextualToolCall.MissingCloser]), HarnessToolCatalog.All);
        Assert.Contains("contained 3 tool calls (`exec`, `file_read`) written as plain text with a repeated <tool_call> opener, " +
            "a repeated </tool_call> closer and a missing </tool_call> closer.", several, StringComparison.Ordinal);
        Assert.Contains("written as plain text that the provider did not parse.",
            TextualToolCall.Correction(new(1, [ExecTool.Name], []), HarnessToolCatalog.All), StringComparison.Ordinal);
    }

    [Fact]
    public void TheFailureAfterTheLimitSaysWhatHappenedAndWhatToDo()
    {
        var message = BadToolCalls.LimitMessage("TensorFold", TextualToolCall.Problem(Detect(ProductionReply)!));
        Assert.Equal(
            "TensorFold sent only tool calls that cannot run, 10 replies in a row. Harness ran none of them, told the model each time what was wrong, " +
            "and stopped. The last problem: a call to the `exec` tool was written as plain text with a repeated <tool_call> opener. " +
            "Send a message to go on. If it happens again, check this model's chat template and its server's tool-call parser.",
            message);
        Assert.True(BadToolCalls.LimitMessage("TensorFold", new string('x', 5_000)).Length < 1_000);
    }

    [Fact]
    public void AReplyCountsOnceAndAValidCallStartsTheCountAgain()
    {
        var streak = new BadToolCallStreak(1);
        streak.Observe("2", valid: false);
        streak.Observe("2", valid: false);
        Assert.Equal((2, false), (streak.Count, streak.Plain));
        streak.Observe(null, valid: false);
        Assert.Equal((3, true, false), (streak.Count, streak.Plain, streak.Exhausted));
        // A valid call makes the whole reply good, whichever comes first.
        streak.Observe("4", valid: false);
        streak.Observe("4", valid: true);
        streak.Observe("4", valid: false);
        Assert.Equal(0, streak.Count);
        for (var reply = 5; reply < 15; reply++) streak.Observe(reply.ToString(System.Globalization.CultureInfo.InvariantCulture), valid: false);
        Assert.True(streak.Exhausted);
    }

    [Fact]
    public void EveryToolHasAShortExampleWithItsRequiredProperties()
    {
        foreach (var tool in HarnessToolCatalog.KnownTools)
        {
            var example = Assert.IsType<string>(BadToolCalls.Example(tool));
            Assert.InRange(example.Length, 2, 600);
            using var json = System.Text.Json.JsonDocument.Parse(example);
            Assert.Equal(ToolCallNormalizer.ForegroundSchema(tool.Name).Required.Order(StringComparer.Ordinal),
                json.RootElement.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal));
        }
        var admission = BadToolCalls.Plainly(new string('e', 2_000), new HarnessToolCall("c", ExecTool.Name, "{"),
            HarnessToolCatalog.All.Single(tool => tool.Name == ExecTool.Name));
        Assert.Equal(ExecTool.MaxErrorLength, admission.Length);
        Assert.EndsWith("If you cannot make the call, say so in your answer.", admission, StringComparison.Ordinal);
    }

    [Fact]
    public void LargeRepliesAreScannedOnceWithoutBacktracking()
    {
        // A megabyte of parameter text, and a megabyte of repeated openers that
        // never form an envelope, both finish as single linear scans.
        var value = new string('x', 1_000_000);
        Assert.NotNull(Detect($"<tool_call>\n<function=exec>\n<parameter=command>\n{value}\n</parameter>\n</function>\n</tool_call>"));
        AssertBroken(string.Concat(Enumerable.Repeat("<tool_call>", 90_000)), dsml: false);
        AssertBroken("<tool_call>\n<function=exec>\n<parameter=command>\n" + value, dsml: false);
        // Many JSON envelopes (with non-ASCII arguments) share one UTF-8 encoding.
        var envelopes = string.Concat(Enumerable.Repeat(
            "<tool_call>{\"name\":\"exec\",\"arguments\":{\"command\":\"echo é😀\"}}</tool_call>\n", 20_000));
        Assert.Equal(20_000, Assert.IsType<TextualToolCall.Detection>(Detect(envelopes)).EnvelopeCount);
        Assert.Equal(20_000, Assert.IsType<TextualToolCall.Detection>(Detect(envelopes.Replace("exec", "nope", StringComparison.Ordinal))).EnvelopeCount);
        Assert.Null(Detect(envelopes + "Done."));
    }

    // DSML tags as V4.1 writes them; V4 has no space after the second bar and names the outer tag tool_calls.
    private const string DsmlOpen = "<｜DSML｜ calls>";
    private const string DsmlClose = "</｜DSML｜ calls>";

    private static string V4(string content) => content
        .Replace("｜ calls>", "｜tool_calls>", StringComparison.Ordinal)
        .Replace("｜DSML｜ ", "｜DSML｜", StringComparison.Ordinal);

    private static string DsmlParameter(string name, string value, string type = "true") =>
        $"<｜DSML｜ parameter name=\"{name}\" string=\"{type}\">{value}</｜DSML｜ parameter>";

    private static string DsmlInvoke(string tool, params string[] parameters) =>
        string.Join('\n', [$"<｜DSML｜ invoke name=\"{tool}\">", .. parameters, "</｜DSML｜ invoke>"]);

    private static string DsmlBlock(params string[] invokes) => string.Join('\n', [DsmlOpen, .. invokes, DsmlClose]);

    private static readonly string DsmlRead = DsmlBlock(DsmlInvoke(FileTools.ReadName, DsmlParameter("path", "src/a.py")));

    private static string DsmlWrite(string content) =>
        DsmlBlock(DsmlInvoke(FileTools.CreateName, DsmlParameter("path", "notes.md"), DsmlParameter("content", content)));

    public static TheoryData<string, string[], string[]> DsmlPositives => new()
    {
        { DsmlRead, [FileTools.ReadName], [] },
        { $"  \n{DsmlRead}\n\n", [FileTools.ReadName], [] },
        // No white space between tags, and other white space there, after the second bar and before the end of a tag.
        { DsmlRead.Replace("\n", "", StringComparison.Ordinal), [FileTools.ReadName], [] },
        { DsmlRead.Replace("\n", "\r\n\t \n", StringComparison.Ordinal), [FileTools.ReadName], [] },
        { DsmlRead.Replace("｜ ", "｜ \n ", StringComparison.Ordinal), [FileTools.ReadName], [] },
        { DsmlRead.Replace("calls>", "calls >", StringComparison.Ordinal), [FileTools.ReadName], [] },
        // One tag spaced as the other version, and the outer name of the other version.
        { DsmlRead.Replace("<｜DSML｜ invoke", "<｜DSML｜invoke", StringComparison.Ordinal), [FileTools.ReadName], [] },
        { DsmlRead.Replace("｜ calls", "｜ tool_calls", StringComparison.Ordinal), [FileTools.ReadName], [] },
        // Several invokes, JSON values, no parameters, and a near-miss name reported canonically.
        { DsmlBlock(DsmlInvoke(ExecTool.Name, DsmlParameter("command", "ls"), DsmlParameter("timeout_seconds", "5", "false")),
            DsmlInvoke(ContextTools.StatusName), DsmlInvoke("Exec", DsmlParameter("command", "a < b && c > d"))),
            [ExecTool.Name, ContextTools.StatusName, ExecTool.Name], [] },
        // A missing outer closer, and a parameter without its string attribute.
        { DsmlRead[..^DsmlClose.Length], [FileTools.ReadName], [TextualToolCall.MissingDsmlCloser] },
        { DsmlRead.Replace(" string=\"true\"", "", StringComparison.Ordinal), [FileTools.ReadName], [] },
        // After prose, also when that prose leaves a backtick, a quote or a code fence open.
        { "Let me look at that file.\n\n" + DsmlRead, [FileTools.ReadName], [] },
        { "Let me look at that file. " + DsmlRead, [FileTools.ReadName], [] },
        { DsmlReply, [ExecTool.Name], [] },
        { "The page says \"not found.\n\n" + DsmlRead, [FileTools.ReadName], [] },
        { "The file starts so:\n```python\nimport os\n\n" + DsmlRead, [FileTools.ReadName], [] },
        // An example in the prose before it is not the call.
        { "A call looks so:\n```\n" + DsmlBlock(DsmlInvoke("get_weather", DsmlParameter("city", "Oslo"))) + "\n```\nNow mine:\n" + DsmlRead,
            [FileTools.ReadName], [] },
        { $"The block opens with `{DsmlOpen}`. Mine:\n" + DsmlRead, [FileTools.ReadName], [] },
        // A value may hold DSML: a whole block (alone, fenced, or with text after it), or single tags.
        { DsmlWrite(DsmlRead), [FileTools.CreateName], [] },
        { "Writing the notes.\n\n" + DsmlWrite($"# Calls\n```\n{DsmlRead}\n```\nThat is one call."), [FileTools.CreateName], [] },
        { DsmlWrite($"First {DsmlBlock(DsmlInvoke("get_weather"))} then {DsmlRead}"), [FileTools.CreateName], [] },
        { DsmlWrite("A value ends with </｜DSML｜ parameter> and a call with </｜DSML｜ invoke>, then " + DsmlClose + "."),
            [FileTools.CreateName], [] },
        { "Noted.\n" + DsmlWrite($"A block opens with {DsmlOpen} on its own line."), [FileTools.CreateName], [] },
        { DsmlWrite(DsmlRead)[..^DsmlClose.Length], [FileTools.CreateName], [TextualToolCall.MissingDsmlCloser] },
        // Only the first of two calls holds DSML in its value; both are found.
        { DsmlBlock(DsmlInvoke(FileTools.CreateName, DsmlParameter("content", $"See {DsmlRead}.")),
            DsmlInvoke(ExecTool.Name, DsmlParameter("command", "cat notes.md"))), [FileTools.CreateName, ExecTool.Name], [] },
    };

    [Theory]
    [MemberData(nameof(DsmlPositives))]
    public void DetectsADsmlBlockThatEndsTheReply(string content, string[] calls, string[] defects)
    {
        // Both versions of the format read the same.
        foreach (var reply in new[] { content, V4(content) })
        {
            var detection = Assert.IsType<TextualToolCall.Detection>(Detect(reply));
            Assert.True(detection.Dsml);
            Assert.Equal(calls.Length, detection.EnvelopeCount);
            Assert.Equal(calls.Distinct(), detection.ToolNames);
            Assert.Equal(defects, detection.Defects);
        }
    }

    public static TheoryData<string> DsmlNegatives => new()
    {
        // An example in a closed code fence, in quotes or in the middle of an answer.
        $"A call looks so:\n\n```\n{DsmlRead}\n```",
        $"```xml\n{DsmlRead}\n```\nThat is how a call looks.",
        $"~~~\n{DsmlRead}\n~~~\n",
        $"It writes `{DsmlRead}`",
        $"It writes \"{DsmlRead}\".",
        DsmlRead + "\n\nThat is how a call looks.",
        $"Before\n{DsmlRead}\nand after.",
        $"```\n{DsmlRead}\n```\nA block always ends with {DsmlClose}",
        // Tags only named, also at the start or the end.
        "The tags are:\n" + DsmlBlock(),
        $"{DsmlOpen} is the tag it opens a block with.",
        $"{DsmlOpen} and {DsmlClose} enclose the calls.",
        $"A block opens with {DsmlOpen} and ends with {DsmlClose}",
        "The bars in ｜DSML｜ are full width.",
    };

    [Theory]
    [MemberData(nameof(DsmlNegatives))]
    public void LeavesDsmlExamplesAlone(string content)
    {
        Assert.Null(Detect(content));
        Assert.Null(Detect(V4(content)));
    }

    // A block that ends the reply, but not one that can be read.
    public static TheoryData<string> DsmlBroken => new()
    {
        DsmlOpen,
        DsmlBlock(),
        "Let me check.\n\n" + DsmlRead[..^DsmlClose.Length],
        // Cut off in a value.
        DsmlRead[..DsmlRead.IndexOf("a.py", StringComparison.Ordinal)],
        DsmlInvoke(ExecTool.Name, DsmlParameter("command", "ls")),
        DsmlRead.Replace("</｜DSML｜ parameter>", "", StringComparison.Ordinal),
        DsmlRead.Replace("</｜DSML｜ invoke>", "", StringComparison.Ordinal),
        DsmlRead.Replace("<｜DSML｜ parameter", "stray text\n<｜DSML｜ parameter", StringComparison.Ordinal),
        DsmlRead.Replace("</｜DSML｜ invoke>", "</｜DSML｜ invoke> stray text", StringComparison.Ordinal),
        // Not these tags.
        DsmlRead.Replace("name=\"file_read\"", "", StringComparison.Ordinal),
        DsmlRead.Replace("string=\"true\"", "string=\"maybe\"", StringComparison.Ordinal),
        DsmlRead.Replace("invoke name", "invocation name", StringComparison.Ordinal),
        DsmlRead.Replace('｜', '|'),
        DsmlRead.Replace("DSML", "dsml", StringComparison.Ordinal),
        // The outer name of V3.2.
        DsmlRead.Replace("｜ calls", "｜function_calls", StringComparison.Ordinal),
        "Let me check.\n\n" + DsmlRead.Replace(" string=\"true\"", " string=true", StringComparison.Ordinal),
        // Only the outer tags have the marker.
        DsmlUnmarked,
        "Let me check.\n\n" + DsmlUnmarked,
        DsmlUnmarked[..^DsmlClose.Length],
        DsmlOpen + "\n{\"name\":\"file_read\",\"arguments\":{\"path\":\"a.py\"}}\n" + DsmlClose,
        // No outer opener, and the end of a call whose start is in the reply before it.
        "Let me check.\n\n" + DsmlRead[DsmlOpen.Length..],
        DsmlRead[DsmlRead.IndexOf("a.py", StringComparison.Ordinal)..],
    };

    private const string DsmlUnmarked =
        DsmlOpen + "\n<invoke name=\"file_read\">\n<parameter name=\"path\" string=\"true\">a.py</parameter>\n</invoke>\n" + DsmlClose;

    [Theory]
    [MemberData(nameof(DsmlBroken))]
    public void AReplyThatEndsWithABrokenDsmlBlockIsNoAnswer(string content)
    {
        AssertBroken(content, dsml: true);
        AssertBroken(V4(content), dsml: true);
    }

    [Fact]
    public void ADsmlCallToAToolThatDoesNotExistIsNoAnswer()
    {
        // Also beside a real one, and with a real one quoted in its value.
        foreach (var (content, unknown, names) in new (string, string, string[])[]
        {
            (DsmlBlock(DsmlInvoke("delete_everything", DsmlParameter("path", "/"))), "delete_everything", []),
            (DsmlBlock(DsmlInvoke("submit_skill_discovery")), "submit_skill_discovery", []),
            (DsmlBlock(DsmlInvoke(ExecTool.Name, DsmlParameter("command", "ls")), DsmlInvoke("nope")), "nope", [ExecTool.Name]),
            ("Let me check.\n\n" + DsmlBlock(DsmlInvoke("nope", DsmlParameter("note", DsmlRead))), "nope", []),
        })
            foreach (var reply in new[] { content, V4(content) })
            {
                var detection = Assert.IsType<TextualToolCall.Detection>(Detect(reply));
                Assert.Equal((true, unknown), (detection.Dsml, detection.UnknownTool));
                Assert.Equal(names, detection.ToolNames);
            }
    }

    [Fact]
    public void DsmlCallsCountOnlyForToolsAdvertisedToTheRun()
    {
        var create = DsmlBlock(DsmlInvoke(SubagentTools.SubagentName, DsmlParameter("action", "create")));
        Assert.Equal([SubagentTools.SubagentName],
            Assert.IsType<TextualToolCall.Detection>(TextualToolCall.Detect(create, HarnessToolCatalog.All)).ToolNames);
        AssertUnknownInAChild(create);
    }

    [Fact]
    public void DsmlMessagesNameNoToolCallEnvelopeAndNoArguments()
    {
        var detection = Detect(DsmlReply)!;
        Assert.Equal(
            "[Harness runtime correction] An assistant reply in this turn contained a call to the `exec` tool written as plain text " +
            "that the provider did not parse. It was not delivered as a structured tool call, so Harness executed nothing from it. " +
            "To run a tool, call it again through the tool interface. A correct call to `exec` has arguments like {\"command\":\"<command>\"}. " +
            "If you need no tool, answer normally.",
            TextualToolCall.Correction(detection, HarnessToolCatalog.All));
        Assert.Equal("a call to the `exec` tool was written as plain text that the provider did not parse.", TextualToolCall.Problem(detection));

        var unclosed = Detect(DsmlRead[..^DsmlClose.Length])!;
        Assert.Contains("written as plain text with a missing closing DSML calls tag. ",
            TextualToolCall.Correction(unclosed, HarnessToolCatalog.All), StringComparison.Ordinal);
    }

    [Fact]
    public void LargeDsmlRepliesAreReadInOnePass()
    {
        // About the largest reply a run accepts, of the shapes that would make a reader that tries one start, one value
        // end or one attribute after another take quadratic time.
        const int size = 1_000_000;
        static string Fill(string part) => string.Concat(Enumerable.Repeat(part, size / part.Length));
        var closer = "</｜DSML｜ parameter>";
        Assert.Equal([FileTools.CreateName], Assert.IsType<TextualToolCall.Detection>(Detect(DsmlWrite(Fill("x")))).ToolNames);
        Assert.NotNull(Detect(DsmlWrite(Fill(closer + "."))));
        Assert.NotNull(Detect(DsmlWrite(Fill(DsmlRead + "."))));
        Assert.NotNull(Detect(Fill(DsmlOpen) + DsmlRead));
        Assert.NotNull(Detect(DsmlBlock(Fill(DsmlInvoke(ExecTool.Name)))));
        AssertBroken(Fill(DsmlOpen), dsml: true);
        AssertBroken(Fill(DsmlOpen + DsmlInvoke(ExecTool.Name)) + DsmlClose + DsmlClose, dsml: true);
        AssertBroken(DsmlOpen + "<｜DSML｜ invoke name=\"exec\">" + Fill(DsmlParameter("a", "b")) + DsmlClose, dsml: true);
        Assert.Null(Detect("Tags: " + Fill(DsmlOpen)));
        Assert.Null(Detect(Fill("<｜DSML｜ parameter name=\"") + DsmlClose));
        Assert.Null(Detect("<｜DSML｜" + Fill(" ") + DsmlClose));
    }
}
