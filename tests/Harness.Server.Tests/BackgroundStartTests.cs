using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

/// <summary>The two options that start a call in the background (docs/execution.md "Starting a call in the background").</summary>
public sealed class BackgroundStartTests
{
    private static readonly Dictionary<string, string> Calls = new()
    {
        [ExecTool.Name] = "\"command\":\"make\"",
        [SshTool.Name] = "\"action\":\"run\",\"targets\":[\"build\"],\"command\":\"make\"",
        [ImageGenerateTool.Name] = "\"prompt\":\"A mountain\",\"negative_prompt\":\"blur\"",
        [ImageEditTool.Name] = "\"source_image\":\"a.png\",\"prompt\":\"A mountain\",\"negative_prompt\":\"blur\"",
        [ImageUpscaleTool.Name] = "\"source_image\":\"a.png\"",
        [VideoGenerateTool.Name] = "\"start_image\":\"a.png\",\"prompt\":\"The boat leaves\""
    };

    public static TheoryData<string> Tools => new(Calls.Keys);

    private static (bool Read, BackgroundStart Start, string? Error) Parse(string tool, string options)
    {
        var json = $"{{{Calls[tool]}{options}}}";
        if (tool == ExecTool.Name)
        {
            var read = ExecTool.TryParseArguments(json, out _, out var background, out _, out _, out _, out _, out var yields, out var failure);
            return (read, new(background, yields), failure);
        }
        if (tool == SshTool.Name)
        {
            var read = SshTool.TryParseArguments(json, out var ssh, out var failure);
            return (read, ssh?.Start ?? default, failure);
        }
        var parsed = ImageTools.TryParse(tool, json, out var image, out var error);
        return (parsed, image?.Start ?? default, error);
    }

    [Theory]
    [MemberData(nameof(Tools))]
    public void BothOptionsMeanTheSameOnEveryToolThatHasThem(string tool)
    {
        foreach (var (options, expected) in new (string, BackgroundStart)[]
        {
            ("", new(false, false)), (",\"background\":false,\"yield\":false", new(false, false)), (",\"background\":true", new(true, false)),
            (",\"background\":true,\"yield\":true", new(true, true)), (",\"yield\":true", new(true, true))
        })
        {
            var (read, start, error) = Parse(tool, options);
            Assert.True(read, error);
            Assert.Equal(expected, start);
        }
        var contradiction = Parse(tool, ",\"background\":false,\"yield\":true");
        Assert.False(contradiction.Read);
        Assert.Contains(BackgroundStart.YieldNeedsBackground, contradiction.Error, StringComparison.Ordinal);
        foreach (var name in BackgroundStart.Properties)
        {
            var wrong = Parse(tool, $",\"{name}\":\"yes\"");
            Assert.False(wrong.Read);
            Assert.Contains($"'{name}' must be", wrong.Error, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void TheCatalogOffersTheOptionsOnExactlyTheLongCallsThatHarnessRuns()
    {
        var offered = HarnessToolCatalog.All.Append(SshTool.ToolDefinition).Where(tool => tool.InputSchema.GetProperty("properties").TryGetProperty(BackgroundStart.Yield, out _));
        Assert.Equal(Calls.Keys.Order(), offered.Select(tool => tool.Name).Order());
        Assert.All(offered, tool => Assert.True(tool.InputSchema.GetProperty("properties").TryGetProperty(BackgroundStart.Background, out _)));
    }

    // Nothing would ever wake the turn.
    [Fact]
    public void ATurnCannotWaitForACommandWithoutAnEnd()
    {
        Assert.False(ExecTool.TryParseArguments("""{"command":"serve","yield":true,"timeout_seconds":-1}""",
            out _, out _, out _, out _, out _, out _, out _, out var error));
        Assert.Contains("yield", error, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Paused until a command ends. Harness will wake this conversation then.", ExecTool.Name)]
    [InlineData("Paused until a picture is ready. Harness will wake this conversation then.", ImageEditTool.Name)]
    [InlineData("Paused until one of 2 pictures is ready. Harness will wake this conversation then.", ImageEditTool.Name, ImageGenerateTool.Name)]
    [InlineData("Paused until a picture is ready or one of 2 commands ends. Harness will wake this conversation then.",
        ImageUpscaleTool.Name, ExecTool.Name, ExecTool.Name)]
    [InlineData("Paused until a video is ready. Harness will wake this conversation then.", VideoGenerateTool.Name)]
    public void TheReplySaysWhatTheTurnWaitsFor(string expected, params string[] tools) =>
        Assert.Equal(expected, BackgroundStart.AssistantContent(tools));
}
