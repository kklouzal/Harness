using Xunit;

namespace Harness.Server.Tests;

public sealed class TextualToolCallTests
{
    // Production run 7d570aa9 (TensorFold, Qwen XML tool template): the duplicated
    // opener made TensorFold's parser keep the call as content, and the run ended
    // "succeeded" with this text as its final answer.
    internal const string ProductionReply =
        "<tool_call>\n<tool_call>\n<function=exec>\n<parameter=command>\ncd /workspaces/2d877268-0fd3-4e6a-9787-8b16b975fc6d; grep -n \"maxAfford\\|function P\\|function Pbase\\|function bldCost\\|function bldProd\\|function allMult\\|function autoClickRate\\|function clickVal\\|function clickEvt\\|function buyUpg\\|function buyRes\\|function buildCostMult\" src/js/01_state.js; sed -n '1,12p' src/js/01_state.js; echo ....08-ui-251-330....; sed -n '251,330p' src/js/08_ui.js; echo ....08-331-419....; sed -n '331,419p' src/js/08_ui.js; echo ....08-126-142....; sed -n '126,142p' src/js/08_ui.js; echo ....08-39-59....; sed -n '39,59p' src/js/08_ui.js\n</parameter>\n</function>\n</tool_call>";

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
        // A parameterless call, and a unique near-miss name reported canonically.
        { "<tool_call><function=context_status></function></tool_call>", 1, [ContextTools.StatusName], [] },
        { "<tool_call>\n<function=Exec>\n<parameter=command>\nls\n</parameter>\n</function>\n</tool_call>",
            1, [ExecTool.Name], [] },
    };

    [Theory]
    [MemberData(nameof(Positives))]
    public void DetectsRepliesThatAreEntirelyAdvertisedToolCallEnvelopes(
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
        // Prose around an envelope or an example of the syntax is an answer.
        "I'll run this next:\n<tool_call>\n<function=exec>\n<parameter=command>\nls\n</parameter>\n</function>\n</tool_call>",
        "<tool_call>\n<function=exec>\n<parameter=command>\nls\n</parameter>\n</function>\n</tool_call>\nThat is how a call looks.",
        "Use `<tool_call>` tags with `<function=exec>` to run a command.",
        "```xml\n<tool_call>\n<function=exec>\n<parameter=command>\nls\n</parameter>\n</function>\n</tool_call>\n```",
        "```\n<tool_call>{\"name\":\"exec\",\"arguments\":{}}</tool_call>\n```",
        // Unknown, private and unadvertised names.
        "<tool_call>\n<function=delete_everything>\n<parameter=path>\n/\n</parameter>\n</function>\n</tool_call>",
        "<tool_call>{\"name\":\"submit_skill_discovery\",\"arguments\":{}}</tool_call>",
        "<tool_call>\n<function=exec>\n</function>\n</tool_call>\n<tool_call>\n<function=nope>\n</function>\n</tool_call>",
        // Not one of the two envelope shapes, or not complete.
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
        "<TOOL_CALL>\n<function=exec>\n</function>\n</TOOL_CALL>",
    };

    [Theory]
    [MemberData(nameof(Negatives))]
    public void LeavesOrdinaryAnswersAndUnadvertisedCallsAlone(string content) =>
        Assert.Null(Detect(content));

    [Theory]
    [InlineData("""<tool_call>{"name":"\uD800","arguments":{}}</tool_call>""")]
    [InlineData("""<tool_call>{"name":"\uDFFF","arguments":{}}</tool_call>""")]
    [InlineData("""<tool_call>{"\uD800":"exec","arguments":{}}</tool_call>""")]
    [InlineData("""<tool_call>{"name":"exec","\uDFFF":{}}</tool_call>""")]
    [InlineData("""<tool_call>{"name":"\uD800","name":"exec","arguments":{}}</tool_call>""")]
    public void MalformedEscapedUnicodeLeavesTheTextUnrecognized(string content) =>
        Assert.Null(Detect(content));

    [Fact]
    public void TextualNamesRespectTheStructuredCallTransportBound()
    {
        var oversized = ExecTool.Name + new string(' ', HarnessProviderLimits.MaxToolNameLength);
        Assert.Null(Detect("<tool_call>" + System.Text.Json.JsonSerializer.Serialize(new
        {
            name = oversized,
            arguments = new { command = "printf sentinel" }
        }) + "</tool_call>"));
    }

    [Fact]
    public void OnlyToolsAdvertisedToTheRunCount()
    {
        const string create = "<tool_call>\n<function=subagent>\n<parameter=action>\ncreate\n</parameter>\n</function>\n</tool_call>";
        Assert.Equal([SubagentTools.SubagentName],
            Assert.IsType<TextualToolCall.Detection>(TextualToolCall.Detect(create, HarnessToolCatalog.All)).ToolNames);
        Assert.Null(TextualToolCall.Detect(create, HarnessToolCatalog.ChildTools));
    }

    [Fact]
    public void CorrectionNamesTheToolAndDefectWithoutEchoingArguments()
    {
        var detection = Detect(ProductionReply)!;
        var correction = TextualToolCall.Correction(detection);
        Assert.Equal(
            "[Harness runtime correction] An assistant reply in this turn contained a call to the `exec` tool written as plain text " +
            "with a repeated <tool_call> opener. It was not delivered as a structured tool call, so Harness executed nothing from it. " +
            "To run a tool, call it again through the tool interface with exactly one <tool_call> envelope per call " +
            "(one opener and one closer); otherwise answer normally.",
            correction);
        Assert.DoesNotContain("grep", correction, StringComparison.Ordinal);
        Assert.DoesNotContain("/workspaces", correction, StringComparison.Ordinal);

        var several = TextualToolCall.Correction(new(3, [ExecTool.Name, FileTools.ReadName],
            [TextualToolCall.RepeatedOpener, TextualToolCall.RepeatedCloser, TextualToolCall.MissingCloser]));
        Assert.Contains("contained 3 tool calls (`exec`, `file_read`) written as plain text with a repeated <tool_call> opener, " +
            "a repeated </tool_call> closer and a missing </tool_call> closer.", several, StringComparison.Ordinal);
        Assert.Contains("written as plain text that the provider did not parse.",
            TextualToolCall.Correction(new(1, [ExecTool.Name], [])), StringComparison.Ordinal);
    }

    [Fact]
    public void ExhaustedFailureIsActionableBoundedAndArgumentFree()
    {
        var message = TextualToolCall.ExhaustedMessage("TensorFold", Detect(ProductionReply)!);
        Assert.Equal(
            "TensorFold returned a call to the `exec` tool as plain text instead of a structured tool call 3 times in this run " +
            "(latest with a repeated <tool_call> opener). Harness executed none of them and stopped after the correction limit. " +
            "Check the provider's tool-call parser and chat template for this model, then continue the conversation.",
            message);
        Assert.True(message.Length < 1_000);
        Assert.Equal(2, TextualToolCall.MaxCorrectionsPerRun);
    }

    [Fact]
    public void LargeRepliesAreScannedOnceWithoutBacktracking()
    {
        // A megabyte of parameter text, and a megabyte of repeated openers that
        // never form an envelope, both finish as single linear scans.
        var value = new string('x', 1_000_000);
        Assert.NotNull(Detect($"<tool_call>\n<function=exec>\n<parameter=command>\n{value}\n</parameter>\n</function>\n</tool_call>"));
        Assert.Null(Detect(string.Concat(Enumerable.Repeat("<tool_call>", 90_000))));
        Assert.Null(Detect("<tool_call>\n<function=exec>\n<parameter=command>\n" + value));
        // Many JSON envelopes (with non-ASCII arguments) share one UTF-8 encoding.
        var envelopes = string.Concat(Enumerable.Repeat(
            "<tool_call>{\"name\":\"exec\",\"arguments\":{\"command\":\"echo é😀\"}}</tool_call>\n", 20_000));
        Assert.Equal(20_000, Assert.IsType<TextualToolCall.Detection>(Detect(envelopes)).EnvelopeCount);
        Assert.Null(Detect(envelopes + "Done."));
    }
}
