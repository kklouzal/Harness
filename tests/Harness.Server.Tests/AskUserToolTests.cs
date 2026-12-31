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
            Assert.Single(AskUserTool.ToChannelQuestions(id, Parse("The plan is ready. Switch to Build?", true))).Prompt);
        Assert.Equal("Which one?", AskUserTool.ToChannelQuestions(id, Parse("Which one?", false))[0].Prompt);
        var full = new string('x', ChannelPresentationContract.MaxQuestionPromptCharacters);
        Assert.Equal(full, AskUserTool.ToChannelQuestions(id, Parse(full, true))[0].Prompt);
        Assert.Equal("The plan is ready. Switch to Build?", AskUserTool.ToQuestions(id, Parse("The plan is ready. Switch to Build?", true))[0].Prompt);
    }

    [Fact]
    public void ParsesBoundedQuestionAndBuildsProviderNeutralFallback()
    {
        var json = JsonSerializer.Serialize(new
        {
            questions = new[]
            {
                new
                {
                    prompt = "Which environments should I deploy?",
                    choices = new object[]
                    {
                        new { label = "Staging", description = "Internal validation" },
                        new { label = "Production" }
                    },
                    allow_multiple = true
                }
            }
        });

        Assert.True(AskUserTool.TryParseArguments(
            json, out var arguments, out var error), error);
        Assert.NotNull(arguments);
        var question = Assert.Single(AskUserTool.ToQuestions(
            Guid.Parse("123e4567-e89b-42d3-a456-426614174000"), arguments!));
        Assert.Equal("123e4567e89b42d3a456426614174000", question.Id);
        Assert.True(question.AllowMultiple);
        Assert.True(question.AllowCustomResponse);
        Assert.Equal(["1", "2"], question.Choices.Select(choice => choice.Id));
        Assert.Equal(
            "Which environments should I deploy?\n\n" +
            "1. Staging — Internal validation\n" +
            "2. Production\n\n" +
            "Answer with one or more numbers separated by commas, or in your own words.",
            AskUserTool.AssistantContent([question]));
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
        var question = Assert.Single(AskUserTool.ProjectQuestions(Guid.NewGuid(), AskUserTool.Name, "succeeded", asked)!);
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
        var asked = Assert.Single(arguments!.Questions);
        Assert.Equal("Which target?", asked.Prompt);
        Assert.Equal(["Staging", "Production", "Neither"], asked.Choices.Select(choice => choice.Label));
        Assert.All(asked.Choices, choice => Assert.Null(choice.Description));
        Assert.Contains("{\"label\":", arguments.Note, StringComparison.Ordinal);
        Assert.Contains("omit description", arguments.Note, StringComparison.Ordinal);
        using var result = JsonDocument.Parse(AskUserTool.ProviderResult(arguments.Note));
        Assert.Equal("awaiting_user", result.RootElement.GetProperty("status").GetString());
        Assert.Equal(arguments.Note, result.RootElement.GetProperty("note").GetString());
        var projected = Assert.Single(AskUserTool.ProjectQuestions(Guid.NewGuid(), AskUserTool.Name, "succeeded", json)!);
        Assert.Equal(["Staging", "Production", "Neither"], projected.Choices.Select(choice => choice.Label));

        Assert.True(AskUserTool.TryParseArguments(
            "{\"prompt\":\"Q?\",\"choices\":[{\"label\":\"A\"},{\"label\":\"B\"}]}", out arguments, out _));
        Assert.Null(arguments!.Note);
        Assert.DoesNotContain("note", AskUserTool.ProviderResult(arguments.Note), StringComparison.Ordinal);
    }

    // One question's fields at the top level, in either spelling: stored calls have this form, and models write it from habit.
    [Theory]
    [InlineData("""{"prompt":"Which?","choices":[{"label":"A"},{"label":"B"}],"allow_multiple":true,"allow_custom_response":false}""")]
    [InlineData("""{"question":"Which?","options":["A","B"],"multiSelect":"true","header":"Pick"}""")]
    [InlineData("""{"questions":[{"question":"Which?","options":[{"label":"A"},{"label":"B"}],"multiSelect":true,"header":"Pick"}]}""")]
    public void TheEarlierFormAndOtherAgentsNamesAreTheSameQuestion(string json)
    {
        Assert.True(AskUserTool.TryParseArguments(json, out var arguments, out var error), error);
        var question = Assert.Single(AskUserTool.ToQuestions(Guid.NewGuid(), arguments!));
        Assert.Equal("Which?", question.Prompt);
        Assert.Equal(["A", "B"], question.Choices.Select(choice => choice.Label));
        Assert.True(question.AllowMultiple);
        // Whatever a call says about it, an answer in the user's own words is always possible.
        Assert.True(question.AllowCustomResponse);
    }

    [Fact]
    public void ACallAsksUpToNinetySixQuestionsWithAndWithoutChoices()
    {
        static string Ask(int count) => JsonSerializer.Serialize(new { questions = Enumerable.Range(1, count).Select(number => new { prompt = $"Question {number}?" }) });
        Assert.True(AskUserTool.TryParseArguments(Ask(AskUserTool.MaxQuestions), out var arguments, out var error), error);
        var execution = Guid.NewGuid();
        var questions = AskUserTool.ToQuestions(execution, arguments!);
        Assert.Equal(96, questions.Count);
        Assert.Equal(execution.ToString("N"), questions[0].Id);
        // Each question has an identity of its own, the same at every reading and valid as a channel control's.
        Assert.Equal(96, questions.Select(question => question.Id).Distinct().Count());
        Assert.Equal(questions.Select(question => question.Id), AskUserTool.ToQuestions(execution, arguments!).Select(question => question.Id));
        Assert.All(questions.Skip(1), question => Assert.Matches("^[0-9a-f]{12}5[0-9a-f]{3}[89ab][0-9a-f]{15}$", question.Id));
        Assert.All(questions, question => Assert.Empty(question.Choices));
        foreach (var count in new[] { 0, AskUserTool.MaxQuestions + 1 })
        {
            Assert.False(AskUserTool.TryParseArguments(Ask(count), out _, out error));
            Assert.Contains("1 to 96", error);
        }
    }

    [Fact]
    public void SeveralQuestionsReadAsOneNumberedReply()
    {
        const string json = """
            {"questions":[{"prompt":"Which color?","choices":[{"label":"Red","description":"Warm"},{"label":"Blue"}]},
                {"prompt":"Which sizes?","choices":[{"label":"S"},{"label":"M"}],"allow_multiple":true},{"prompt":"What is its name?"}]}
            """;
        Assert.True(AskUserTool.TryParseArguments(json, out var arguments, out var error), error);
        Assert.Equal("I have 3 questions:\n\n1. Which color? (Red / Blue)\n\n2. Which sizes? (one or more of: S / M)\n\n3. What is its name?",
            AskUserTool.AssistantContent(AskUserTool.ToQuestions(Guid.NewGuid(), arguments!)));
        // The Build-mode request is one question by itself: its answer switches the mode.
        Assert.False(AskUserTool.TryParseArguments(json.TrimEnd()[..^1] + ",\"intent\":\"request_build_mode\"}", out _, out error));
        Assert.Contains("exactly one question", error);
    }

    [Theory]
    [InlineData("{\"prompt\":\"Q?\",\"choices\":[{\"label\":\"A\"},{\"label\":\"B\"}],\"extra\":true}", "unsupported property 'extra'")]
    [InlineData("{\"prompt\":\"Q?\",\"choices\":[{\"label\":\"A\"},{\"text\":\"B\"}]}", "choice 2")]
    [InlineData("{\"prompt\":\"Q?\",\"choices\":[{\"label\":\"A\"},{\"label\":\"\"}]}", "choice 2 requires a nonblank label")]
    [InlineData("{\"prompt\":\"Q?\",\"choices\":[{\"label\":\"Same\"},{\"label\":\"Same\"}]}", "'Same' appears more than once")]
    [InlineData("{\"prompt\":\"Q?\",\"choices\":[{\"label\":\"A\"}]}", "2 to 12")]
    [InlineData("{\"prompt\":\"Q?\",\"choices\":[{\"label\":\"A\"},{\"label\":\"B\"}],\"allow_multiple\":\"yes\"}", "allow_multiple must be a boolean")]
    [InlineData("{\"questions\":[{\"prompt\":\"Q?\"},{\"prompt\":\"\"}]}", "question 2: requires prompt")]
    [InlineData("{\"questions\":[{\"prompt\":\"Q?\",\"choices\":[{\"label\":\"A\"},{\"text\":\"B\"}]}]}", "question 1: choice 2")]
    [InlineData("{\"questions\":[{\"prompt\":\"Q?\"}],\"prompt\":\"Also?\"}", "unsupported property 'prompt'")]
    [InlineData("{\"questions\":[{\"prompt\":\"Q?\",\"question\":\"Also?\"}]}", "both 'question' and 'prompt'")]
    public void RejectionsNameTheQuestionAndTheFieldToChange(string json, string expected)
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

        var question = Assert.Single(AskUserTool.ProjectQuestions(
            executionId, AskUserTool.Name, "succeeded", json)!);

        Assert.Equal(executionId.ToString("N"), question.Id);
        Assert.Equal("Choose a target.", question.Prompt);
        Assert.True(question.AllowCustomResponse);
        Assert.Null(AskUserTool.ProjectQuestions(executionId, "exec", "succeeded", json));
        Assert.Null(AskUserTool.ProjectQuestions(executionId, AskUserTool.Name, "failed", json));
        Assert.Null(AskUserTool.ProjectQuestions(executionId, AskUserTool.Name, "succeeded", "{}"));
        Assert.Null(AskUserTool.ProjectQuestions(executionId, AskUserTool.Name, "succeeded", null));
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
