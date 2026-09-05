using Xunit;

namespace Harness.Server.Tests;

public sealed class CronToolsTests
{
    [Theory]
    [InlineData("{\"\\ud800\":1}")]
    [InlineData("{\"job_id\":\"\\ud800\"}")]
    [InlineData("{\"job_id\":\"\\udc00\"}")]
    public void ListRejectsUnpairedSurrogatesAsArgumentErrors(string json)
    {
        Assert.False(CronTools.TryParseListArguments(json, out var arguments, out var error));
        Assert.Null(arguments);
        Assert.Contains("valid Unicode", error, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("{\"\\ud800\":1}")]
    [InlineData("{\"action\":\"\\ud800\"}")]
    [InlineData("{\"action\":\"create\",\"prompt\":\"\\udc00\",\"interval_seconds\":60}")]
    public void EditRejectsUnpairedSurrogatesAsArgumentErrors(string json)
    {
        Assert.False(CronTools.TryParseEditArguments(json, out var arguments, out var error));
        Assert.Null(arguments);
        Assert.Contains("valid Unicode", error, StringComparison.Ordinal);
    }

    [Fact]
    public void EditPreservesValidEscapedSupplementaryCharacters()
    {
        Assert.True(CronTools.TryParseEditArguments(
            "{\"action\":\"create\",\"prompt\":\"Review \\ud83d\\ude80\",\"interval_seconds\":60}",
            out var arguments, out var error), error);
        Assert.Equal("Review 🚀", arguments!.Prompt);
    }

    [Fact]
    public void EditDefinitionStatesFirstRunAndExactCadence()
    {
        Assert.Contains("schedules the first run one interval from now",
            CronTools.EditToolDefinition.Description, StringComparison.Ordinal);
        Assert.Contains("advance by exactly interval_seconds",
            CronTools.EditToolDefinition.Description, StringComparison.Ordinal);
    }

    [Fact]
    public void ListArgumentsSupportBoundedPagesOrOneExactJob()
    {
        Assert.True(CronTools.TryParseListArguments(
            "{\"limit\":5,\"offset\":10}", out var page, out var error), error);
        Assert.Equal(5, page!.Limit);
        Assert.Equal(10, page.Offset);
        Assert.Null(page.JobId);

        var id = Guid.NewGuid();
        Assert.True(CronTools.TryParseListArguments(
            $"{{\"job_id\":\"{id:D}\"}}", out var exact, out error), error);
        Assert.Equal(id, exact!.JobId);
        Assert.False(CronTools.TryParseListArguments(
            $"{{\"job_id\":\"{id:D}\",\"limit\":1}}", out _, out _));
        Assert.False(CronTools.TryParseListArguments(
            "{\"limit\":51}", out _, out _));
        Assert.False(CronTools.TryParseListArguments(
            "{\"limit\":1,\"limit\":2}", out _, out _));
    }

    [Fact]
    public void EditArgumentsEnforceActionSpecificMinimalContracts()
    {
        Assert.True(CronTools.TryParseEditArguments(
            "{\"action\":\"create\",\"prompt\":\"Inspect.\",\"interval_seconds\":60,\"isolated\":true,\"one_shot\":true}",
            out var create,
            out var error), error);
        Assert.Equal("create", create!.Action);
        Assert.True(create.Isolated);
        Assert.True(create.OneShot);

        var id = Guid.NewGuid();
        Assert.True(CronTools.TryParseEditArguments(
            $"{{\"action\":\"edit\",\"job_id\":\"{id:D}\",\"expected_revision\":2,\"prompt\":\"Revised.\"}}",
            out var edit,
            out error), error);
        Assert.Equal(2, edit!.ExpectedRevision);
        Assert.Equal("Revised.", edit.Prompt);

        Assert.True(CronTools.TryParseEditArguments(
            $"{{\"action\":\"remove\",\"job_id\":\"{id:D}\",\"expected_revision\":2}}",
            out var remove,
            out error), error);
        Assert.Equal("remove", remove!.Action);

        Assert.False(CronTools.TryParseEditArguments(
            "{\"action\":\"create\",\"prompt\":\"Missing cadence\"}", out _, out _));
        Assert.False(CronTools.TryParseEditArguments(
            $"{{\"action\":\"edit\",\"job_id\":\"{id:D}\",\"expected_revision\":2}}",
            out _, out _));
        Assert.False(CronTools.TryParseEditArguments(
            $"{{\"action\":\"remove\",\"job_id\":\"{id:D}\",\"expected_revision\":2,\"isolated\":true}}",
            out _, out _));
    }

    [Fact]
    public void PromptPreviewIsCompactAndDeterministic()
    {
        Assert.Equal("one two three", CronTools.PromptPreview(" one\n two   three "));
        var preview = CronTools.PromptPreview(new string('x', CronTools.PromptPreviewLength + 20));
        Assert.Equal(CronTools.PromptPreviewLength, preview.Length);
        Assert.EndsWith("…", preview, StringComparison.Ordinal);
    }
}
