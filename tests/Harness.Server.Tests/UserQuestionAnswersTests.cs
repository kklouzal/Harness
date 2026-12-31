using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

// The message that answers an ask_user call. The web composes the same text: web/src/askUser.test.ts reads the same fixture.
public sealed class UserQuestionAnswersTests
{
    private sealed record Case(string Name, string[] Prompts, string?[] Answers, string? Text, int? Maximum);

    [Fact]
    public void QuestionsArePairedWithTheirAnswersAsInTheSharedFixture()
    {
        var cases = JsonSerializer.Deserialize<Case[]>(File.ReadAllText(
            Path.Combine(AppContext.BaseDirectory, "Fixtures", "user-question-answers.json")), JsonSerializerOptions.Web)!;
        Assert.NotEmpty(cases);
        Assert.All(cases, item => Assert.Equal((item.Name, item.Text), (item.Name, item.Maximum is { } maximum
            ? UserQuestionAnswers.Compose(item.Prompts, item.Answers, maximum) : UserQuestionAnswers.Compose(item.Prompts, item.Answers))));
    }

    [Fact]
    public void TheMessageOfTheLargestCallFitsAMessageWhenItsAnswersDo()
    {
        var prompts = Enumerable.Range(0, AskUserTool.MaxQuestions).Select(index => $"{index}: {new string('q', 600)}").ToArray();
        var text = UserQuestionAnswers.Compose(prompts, [.. prompts.Select(_ => (string?)new string('a', 100))]);
        Assert.NotNull(text);
        Assert.InRange(text.Length, 1, FeatureEndpoints.MaxMessageLength);
        Assert.StartsWith("Q1: 0: qqq", text, StringComparison.Ordinal);
        Assert.EndsWith($"A{AskUserTool.MaxQuestions}: {new string('a', 100)}", text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("2", false, "Blue")]
    [InlineData("#2.", false, "Blue")]
    [InlineData("blue", false, "Blue")]
    [InlineData("4", false, null)]
    [InlineData("0", false, null)]
    [InlineData("1 and 3", false, null)]
    [InlineData("3, 1", true, "Red|Green")]
    [InlineData("1 and 3", true, "Red|Green")]
    [InlineData("Selected options: Red; Green", true, "Red|Green")]
    [InlineData("Selected options: Red; Pink", true, null)]
    [InlineData("I like 2 of them", true, null)]
    [InlineData("the blue one", false, null)]
    public void AChannelMessageNamesChoicesOnlyByTheirNumberOrLabel(string text, bool multiple, string? labels)
    {
        var question = new AskUserTool.Question("Which color?", [new("Red", null), new("Blue", null), new("Green", null)], multiple);
        Assert.Equal(labels?.Split('|'), ChannelQuestions.Chosen(question, text));
    }

    [Theory]
    [InlineData("a", "a")]
    [InlineData("A", "A")]
    [InlineData("yes", null)]
    [InlineData("YES", "YES")]
    public void LabelsThatDifferOnlyInCaseAreNamedExactly(string text, string? label)
    {
        var question = new AskUserTool.Question("Which one?", [new("A", null), new("a", null), new("Yes", null), new("YES", null)], false);
        Assert.Equal(label is null ? null : [label], ChannelQuestions.Chosen(question, text));
    }
}
