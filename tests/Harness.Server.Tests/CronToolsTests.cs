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
        Assert.Contains("first run after one interval",
            CronTools.EditToolDefinition.Description, StringComparison.Ordinal);
        Assert.Contains("repeats at that cadence",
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

    // Production cron_edit rejections named a rule but not which fields to change. Removal
    // stays strict (it is destructive), but every rejection now says exactly what to send.
    [Theory]
    [InlineData("{\"action\":\"remove\",\"job_id\":\"11111111-1111-4111-8111-111111111111\",\"expected_revision\":2,\"prompt\":\"x\",\"interval_seconds\":60}",
        "drop prompt, interval_seconds, or use action 'edit'")]
    [InlineData("{\"action\":\"remove\",\"job_id\":\"11111111-1111-4111-8111-111111111111\"}", "requires expected_revision;")]
    [InlineData("{\"action\":\"edit\",\"expected_revision\":2,\"prompt\":\"x\"}", "requires job_id;")]
    [InlineData("{\"action\":\"create\",\"prompt\":\"Missing cadence\"}", "also requires interval_seconds,")]
    [InlineData("{\"action\":\"create\"}", "also requires prompt and interval_seconds,")]
    [InlineData("{\"action\":\"create\",\"job_id\":\"11111111-1111-4111-8111-111111111111\",\"prompt\":\"x\",\"interval_seconds\":60}", "use action 'edit'")]
    [InlineData("{\"action\":\"edit\",\"job_id\":\"11111111-1111-4111-8111-111111111111\",\"expected_revision\":2}", "at least one field to change")]
    [InlineData("{\"action\":\"create\",\"prompt\":\"x\",\"interval_seconds\":30}", "for example 3600 for hourly")]
    public void EditRejectionsNameTheFieldsToChange(string json, string expected)
    {
        Assert.False(CronTools.TryParseEditArguments(json, out var arguments, out var error));
        Assert.Null(arguments);
        Assert.Contains(expected, error, StringComparison.Ordinal);
    }

    // Schema bounds and validator bounds are one contract: each advertised edge parses
    // and the value just beyond it is rejected.
    [Theory]
    [InlineData("list", "limit")]
    [InlineData("list", "offset")]
    [InlineData("edit", "interval_seconds")]
    public void SchemaBoundsMatchTheValidator(string tool, string field)
    {
        var definition = tool == "list" ? CronTools.ListToolDefinition : CronTools.EditToolDefinition;
        var schema = definition.InputSchema.GetProperty("properties").GetProperty(field);
        Assert.Equal("integer", schema.GetProperty("type").GetString());
        var minimum = schema.GetProperty("minimum").GetInt32();
        var maximum = schema.GetProperty("maximum").GetInt32();
        bool Parse(int value) => tool == "list"
            ? CronTools.TryParseListArguments($"{{\"{field}\":{value}}}", out _, out _)
            : CronTools.TryParseEditArguments(
                $"{{\"action\":\"create\",\"prompt\":\"Check.\",\"{field}\":{value}}}", out _, out _);
        Assert.True(Parse(minimum));
        Assert.True(Parse(maximum));
        Assert.False(Parse(minimum - 1));
        Assert.False(Parse(maximum + 1));
    }

    [Fact]
    public void RevisionAliasTargetsTheOnlyDeclaredConcurrencyField()
    {
        var alias = Assert.Single(CronTools.ArgumentAliases);
        Assert.Equal(("revision", "expected_revision"), (alias.Key, alias.Value));
        Assert.True(CronTools.EditToolDefinition.InputSchema.GetProperty("properties").TryGetProperty(alias.Value, out _));
        Assert.False(CronTools.EditToolDefinition.InputSchema.GetProperty("properties").TryGetProperty(alias.Key, out _));
    }

    [Fact]
    public void PromptPreviewIsCompactAndDeterministic()
    {
        Assert.Equal("one two three", CronTools.PromptPreview(" one\n two   three "));
        var preview = CronTools.PromptPreview(new string('x', CronTools.PromptPreviewLength + 20));
        Assert.Equal(CronTools.PromptPreviewLength, preview.Length);
        Assert.EndsWith("…", preview, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(237, true)]
    [InlineData(238, false)]
    public void PromptPreviewKeepsSupplementaryCharactersWholeAtTheTruncationBoundary(int prefixLength, bool keepsEmoji)
    {
        var prefix = new string('x', prefixLength);
        var prompt = prefix + "🚀" + "after";

        var preview = CronTools.PromptPreview(prompt);

        Assert.Equal(prefix + (keepsEmoji ? "🚀" : "") + "…", preview);
        Assert.InRange(preview.Length, 1, CronTools.PromptPreviewLength);
        Assert.True(CronTools.PromptPreviewIsTruncated(prompt));
        _ = new System.Text.UTF8Encoding(false, true).GetBytes(preview);
    }

    [Fact]
    public void ExactBoundSupplementaryPromptRemainsCompleteWithoutAnEllipsis()
    {
        var prompt = new string('x', CronTools.PromptPreviewLength - 2) + "🚀";

        Assert.Equal(prompt, CronTools.PromptPreview(prompt));
        Assert.False(CronTools.PromptPreviewIsTruncated(prompt));
    }
}
