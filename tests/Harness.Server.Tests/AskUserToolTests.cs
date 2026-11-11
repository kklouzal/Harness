using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

public sealed class AskUserToolTests
{
    // A channel has no Switch to Build control: its card for a Build-mode request says how to switch, and any other
    // question, or one with no room left, is shown as asked.
    [Fact]
    public void AChannelShowsHowToSwitchForABuildModeRequestOnly()
    {
        var id = Guid.NewGuid();
        AskUserTool.Arguments Parse(string prompt, bool intent)
        {
            var json = JsonSerializer.Serialize(new Dictionary<string, object?>
            {
                ["prompt"] = prompt,
                ["choices"] = new[] { new { label = "Switch to Build" }, new { label = "Keep planning" } },
                ["intent"] = intent ? AskUserTool.RequestBuildModeIntent : null,
            }.Where(entry => entry.Value is not null).ToDictionary());
            Assert.True(AskUserTool.TryParseArguments(json, out var arguments, out var error), error);
            return arguments!;
        }
        Assert.Equal("The plan is ready. Switch to Build?\n\n" + AskUserTool.ChannelBuildModeHint,
            AskUserTool.ToChannelQuestion(id, Parse("The plan is ready. Switch to Build?", true)).Prompt);
        Assert.Equal("Which one?", AskUserTool.ToChannelQuestion(id, Parse("Which one?", false)).Prompt);
        var full = new string('x', ChannelPresentationContract.MaxQuestionPromptCharacters);
        Assert.Equal(full, AskUserTool.ToChannelQuestion(id, Parse(full, true)).Prompt);
        Assert.Equal("The plan is ready. Switch to Build?", AskUserTool.ToQuestion(id, Parse("The plan is ready. Switch to Build?", true)).Prompt);
    }

    [Fact]
    public void ParsesBoundedQuestionAndBuildsProviderNeutralFallback()
    {
        var json = JsonSerializer.Serialize(new
        {
            prompt = "Which environments should I deploy?",
            choices = new object[]
            {
                new { label = "Staging", description = "Internal validation" },
                new { label = "Production" }
            },
            allow_multiple = true,
            allow_custom_response = true
        });

        Assert.True(AskUserTool.TryParseArguments(
            json, out var arguments, out var error), error);
        Assert.NotNull(arguments);
        var question = AskUserTool.ToQuestion(
            Guid.Parse("123e4567-e89b-42d3-a456-426614174000"), arguments!);
        Assert.Equal("123e4567e89b42d3a456426614174000", question.Id);
        Assert.True(question.AllowMultiple);
        Assert.True(question.AllowCustomResponse);
        Assert.Equal(["1", "2"], question.Choices.Select(choice => choice.Id));
        Assert.Equal(
            "Which environments should I deploy?\n\n" +
            "1. Staging — Internal validation\n" +
            "2. Production\n\n" +
            "Reply with one or more numbers separated by commas.\n" +
            "You may instead reply with a custom response.",
            AskUserTool.AssistantContent(question));
        using var providerResult = JsonDocument.Parse(AskUserTool.ProviderResult());
        Assert.Equal("awaiting_user",
            providerResult.RootElement.GetProperty("status").GetString());
        Assert.False(providerResult.RootElement.TryGetProperty("question", out _));
    }

    [Fact]
    public void BuildModeIntentParsesStrictlyAndAppliesOnlyToACodingConversationInPlanMode()
    {
        const string asked = "{\"prompt\":\"Switch to Build mode?\",\"choices\":[{\"label\":\"Yes\"},{\"label\":\"Not yet\"}],\"intent\":\"request_build_mode\"}";
        Assert.True(AskUserTool.TryParseArguments(asked, out var arguments, out var error), error);
        Assert.Equal(AskUserTool.RequestBuildModeIntent, arguments!.Intent);
        Assert.False(AskUserTool.TryParseArguments(asked.Replace("request_build_mode", "build"), out _, out error));
        Assert.Contains("request_build_mode", error);
        Assert.False(AskUserTool.TryParseArguments(asked.Replace("\"request_build_mode\"", "true"), out _, out _));
        Assert.True(AskUserTool.TryParseArguments("{\"prompt\":\"Which?\",\"choices\":[\"A\",\"B\"]}", out var plain, out _));
        Assert.Null(plain!.Intent);

        Assert.Null(AskUserTool.IntentRefusal(arguments, coding: true, CodingMode.Plan));
        Assert.Null(AskUserTool.IntentRefusal(plain, coding: false, CodingMode.Build));
        Assert.Contains("not a coding conversation", AskUserTool.IntentRefusal(arguments, false, CodingMode.Build));
        Assert.Contains("already in Build mode", AskUserTool.IntentRefusal(arguments, true, CodingMode.Build));
        // The intent is not part of the projected question: every surface renders it unchanged.
        var question = AskUserTool.ProjectQuestion(Guid.NewGuid(), AskUserTool.Name, "succeeded", asked)!;
        Assert.Equal(["Yes", "Not yet"], question.Choices.Select(choice => choice.Label));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"prompt\":\"Question?\",\"choices\":[{\"label\":\"Only\"}]}")]
    [InlineData("{\"prompt\":\"Question?\",\"choices\":[{\"label\":\"A\"},{\"label\":\"B\"}],\"extra\":true}")]
    [InlineData("{\"prompt\":\"Question?\",\"choices\":[{\"label\":\"A\",\"description\":7},{\"label\":\"B\"}]}")]
    [InlineData("{\"prompt\":\"Question?\",\"choices\":[\"A\",{\"label\":\"A \"}]}")]
    [InlineData("{\"prompt\":\"Question?\",\"choices\":[\"A\",\"  \"]}")]
    [InlineData("{\"prompt\":\"Question?\",\"choices\":[{\"label\":\"A\",\"value\":\"a\"},{\"label\":\"B\"}]}")]
    [InlineData("{\"prompt\":\"Question?\",\"prompt\":\"Other?\",\"choices\":[{\"label\":\"A\"},{\"label\":\"B\"}]}")]
    [InlineData("{\"prompt\":\"Question?\",\"choices\":[{\"label\":\"A\",\"label\":\"B\"},{\"label\":\"C\"}]}")]
    [InlineData("{\"prompt\":\"Question?\",\"choices\":[{\"label\":\"Same\"},{\"label\":\"Same\"}]}")]
    public void RejectsMalformedQuestionArguments(string json)
    {
        Assert.False(AskUserTool.TryParseArguments(json, out _, out var error));
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    // Production failures included unspecific choice rejections. Unambiguous shapes
    // (string labels, padded text, empty or null descriptions) now render the intended
    // question and report the canonical form; the same parse drives the UI projection.
    [Fact]
    public void AcceptsUnambiguousChoiceShapesAndReportsTheCanonicalForm()
    {
        const string json = """
            {"prompt":"  Which target?\n","choices":["Staging",{"label":" Production ","description":""},{"label":"Neither","description":null}]}
            """;
        Assert.True(AskUserTool.TryParseArguments(json, out var arguments, out var error), error);
        Assert.Equal("Which target?", arguments!.Prompt);
        Assert.Equal(["Staging", "Production", "Neither"], arguments.Choices.Select(choice => choice.Label));
        Assert.All(arguments.Choices, choice => Assert.Null(choice.Description));
        Assert.Contains("{\"label\":", arguments.Note, StringComparison.Ordinal);
        Assert.Contains("omit description", arguments.Note, StringComparison.Ordinal);
        using var result = JsonDocument.Parse(AskUserTool.ProviderResult(arguments.Note));
        Assert.Equal("awaiting_user", result.RootElement.GetProperty("status").GetString());
        Assert.Equal(arguments.Note, result.RootElement.GetProperty("note").GetString());
        var projected = AskUserTool.ProjectQuestion(Guid.NewGuid(), AskUserTool.Name, "succeeded", json);
        Assert.Equal(["Staging", "Production", "Neither"], projected!.Choices.Select(choice => choice.Label));

        Assert.True(AskUserTool.TryParseArguments(
            "{\"prompt\":\"Q?\",\"choices\":[{\"label\":\"A\"},{\"label\":\"B\"}]}", out arguments, out _));
        Assert.Null(arguments!.Note);
        Assert.DoesNotContain("note", AskUserTool.ProviderResult(arguments.Note), StringComparison.Ordinal);
    }

    [Fact]
    public void ArgumentAliasesTargetDeclaredFieldsOnly()
    {
        var properties = AskUserTool.ToolDefinition.InputSchema.GetProperty("properties");
        Assert.Equal(new Dictionary<string, string>
        {
            ["question"] = "prompt",
            ["options"] = "choices",
            ["multiSelect"] = "allow_multiple"
        }, AskUserTool.ArgumentAliases);
        Assert.All(AskUserTool.ArgumentAliases, alias =>
        {
            Assert.True(properties.TryGetProperty(alias.Value, out _));
            Assert.False(properties.TryGetProperty(alias.Key, out _));
        });
    }

    [Theory]
    [InlineData("{\"prompt\":\"Q?\",\"choices\":[{\"label\":\"A\"},{\"label\":\"B\"}],\"extra\":true}", "unsupported property 'extra'")]
    [InlineData("{\"prompt\":\"Q?\",\"choices\":[{\"label\":\"A\"},{\"text\":\"B\"}]}", "choice 2")]
    [InlineData("{\"prompt\":\"Q?\",\"choices\":[{\"label\":\"A\"},{\"label\":\"\"}]}", "choice 2 requires a nonblank label")]
    [InlineData("{\"prompt\":\"Q?\",\"choices\":[{\"label\":\"Same\"},{\"label\":\"Same\"}]}", "'Same' appears more than once")]
    [InlineData("{\"prompt\":\"Q?\",\"choices\":[{\"label\":\"A\"}]}", "2 to 12")]
    [InlineData("{\"prompt\":\"Q?\",\"choices\":[{\"label\":\"A\"},{\"label\":\"B\"}],\"allow_multiple\":\"yes\"}", "must be booleans")]
    public void RejectionsNameTheFieldToChange(string json, string expected)
    {
        Assert.False(AskUserTool.TryParseArguments(json, out var arguments, out var error));
        Assert.Null(arguments);
        Assert.Contains(expected, error, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("{\"prompt\":\"bad\\u0000question\",\"choices\":[{\"label\":\"A\"},{\"label\":\"B\"}]}")]
    [InlineData("{\"prompt\":\"Question?\",\"choices\":[{\"label\":\"A\\u0000x\"},{\"label\":\"B\"}]}")]
    [InlineData("{\"prompt\":\"Question?\",\"choices\":[{\"label\":\"A\",\"description\":\"bad\\u0000description\"},{\"label\":\"B\"}]}")]
    public void RejectsUnpersistableQuestionText(string json)
    {
        Assert.False(AskUserTool.TryParseArguments(json, out var arguments, out var error));
        Assert.Null(arguments);
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Fact]
    public void PresentationContractRejectsDecodedNulWithoutChangingValidText()
    {
        var value = new ChannelMessagePresentation(ChannelPresentationKind.Notice, "Title", "Summary",
            [new(ChannelPresentationSectionKind.Detail, "Detail", "café 中文 😀")]);
        Assert.Equal(value.Sections[0].Content, ChannelPresentationContract.Validate(value).Sections[0].Content);
        Assert.Throws<ChannelProtocolException>(() => ChannelPresentationContract.Validate(value with { Title = "bad\0title" }));
        Assert.Throws<ChannelProtocolException>(() => ChannelPresentationContract.Validate(value with
        { Sections = [new(ChannelPresentationSectionKind.Detail, "Detail", "bad\0content")] }));
    }

    [Fact]
    public void ProjectsOnlySuccessfulAskUserExecutionsWithoutExposingRawArguments()
    {
        var executionId = Guid.NewGuid();
        const string json = """
            {"prompt":"Choose a target.","choices":[{"label":"Staging"},{"label":"Production"}],"allow_custom_response":true}
            """;

        var question = AskUserTool.ProjectQuestion(
            executionId, AskUserTool.Name, "succeeded", json);

        Assert.NotNull(question);
        Assert.Equal(executionId.ToString("N"), question.Id);
        Assert.Equal("Choose a target.", question.Prompt);
        Assert.True(question.AllowCustomResponse);
        Assert.Null(AskUserTool.ProjectQuestion(executionId, "exec", "succeeded", json));
        Assert.Null(AskUserTool.ProjectQuestion(executionId, AskUserTool.Name, "failed", json));
        Assert.Null(AskUserTool.ProjectQuestion(executionId, AskUserTool.Name, "succeeded", "{}"));
        Assert.Null(AskUserTool.ProjectQuestion(executionId, AskUserTool.Name, "succeeded", null));
    }

    [Fact]
    public void PresentationContractPreservesCollapseIntentAndValidatesQuestionIdentity()
    {
        var turn = ChannelPresentationContract.Validate(new(
            ChannelPresentationKind.TurnResult,
            "Harness response",
            "Done",
            [new(ChannelPresentationSectionKind.Reasoning, "Thinking", "Checked",
                Collapsible: true, InitiallyExpanded: false)]));
        Assert.True(turn.Sections[0].Collapsible);
        Assert.False(turn.Sections[0].InitiallyExpanded);

        var presentation = ChannelPresentationContract.Validate(new(
            ChannelPresentationKind.Question,
            "Harness question",
            "Choose one",
            [],
            [new("Context", 1_000, 8_000, "tokens")],
            ChannelPresentationTone.Informational,
            new("question", "Choose one", [
                new("a", "Alpha"), new("b", "Beta")
            ])));

        Assert.Equal(new ChannelPresentationMetric("Context", 1_000, 8_000, "tokens"),
            Assert.Single(presentation.Metrics!));
        Assert.Throws<ChannelProtocolException>(() =>
            ChannelPresentationContract.Validate(presentation with
            {
                Question = presentation.Question! with
                {
                    Choices = [new("a", "Alpha"), new("a", "Duplicate")]
                }
            }));
        Assert.Throws<ChannelProtocolException>(() =>
            ChannelPresentationContract.Validate(presentation with
            {
                Metrics = [new("Context",
                    ProviderTelemetryContract.MaxJsonSafeInteger + 1,
                    null, "tokens")]
            }));
    }
}
