using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

public sealed class AskUserToolTests
{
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

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"prompt\":\"Question?\",\"choices\":[{\"label\":\"Only\"}]}")]
    [InlineData("{\"prompt\":\" Question?\",\"choices\":[{\"label\":\"A\"},{\"label\":\"B\"}]}")]
    [InlineData("{\"prompt\":\"Question?\",\"choices\":[{\"label\":\"A\"},{\"label\":\"B\"}],\"extra\":true}")]
    [InlineData("{\"prompt\":\"Question?\",\"choices\":[{\"label\":\"A\",\"description\":null},{\"label\":\"B\"}]}")]
    [InlineData("{\"prompt\":\"Question?\",\"prompt\":\"Other?\",\"choices\":[{\"label\":\"A\"},{\"label\":\"B\"}]}")]
    [InlineData("{\"prompt\":\"Question?\",\"choices\":[{\"label\":\"A\",\"label\":\"B\"},{\"label\":\"C\"}]}")]
    [InlineData("{\"prompt\":\"Question?\",\"choices\":[{\"label\":\"Same\"},{\"label\":\"Same\"}]}")]
    public void RejectsMalformedQuestionArguments(string json)
    {
        Assert.False(AskUserTool.TryParseArguments(json, out _, out var error));
        Assert.False(string.IsNullOrWhiteSpace(error));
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

        Assert.Equal("Context: 1,000 / 8,000 tokens (12.5%)",
            ChannelPresentationContract.MetricText(presentation.Metrics![0]));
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
