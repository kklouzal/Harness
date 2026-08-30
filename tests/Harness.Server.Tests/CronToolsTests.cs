using Xunit;

namespace Harness.Server.Tests;

public sealed class CronToolsTests
{
    [Fact]
    public void EditDefinitionDistinguishesGlobalFirstRunStaggerFromExactCadence()
    {
        Assert.Contains("anywhere in the next UTC day independently of cadence",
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
