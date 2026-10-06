using Xunit;

namespace Harness.Server.Tests;

public sealed class DurableToolTextBoundaryTests
{
    [Theory]
    [InlineData("cron_list")]
    [InlineData("cron_edit")]
    [InlineData("exec_history")]
    [InlineData("memory_search")]
    [InlineData("memory_get")]
    [InlineData("memory_edit")]
    [InlineData("attach_file")]
    [InlineData("tts")]
    [InlineData("playwright_page")]
    public void RejectedForeignKeysCannotPoisonDurableDiagnostics(string tool)
    {
        foreach (var key in new[] { "untrusted\\u0000key", "\\ud800", new string('x', 1500) })
        {
            var json = "{\"" + key + "\":true}";
            string? error;
            var accepted = tool switch
            {
                "cron_list" => CronTools.TryParseListArguments(json, out _, out error),
                "cron_edit" => CronTools.TryParseEditArguments(json, out _, out error),
                "exec_history" => ExecHistoryTool.TryParseArguments(json, out _, out error),
                "memory_search" => MemoryTools.TryParseSearchArguments(json, out _, out error),
                "memory_get" => MemoryTools.TryParseGetArguments(json, out _, out error),
                "memory_edit" => MemoryTools.TryParseEditArguments(json, out _, out error),
                "attach_file" => AttachFileTool.TryParseArguments(json, out _, out error),
                "tts" => TextToSpeechTool.TryParseArguments(json, out _, out error),
                "playwright_page" => PlaywrightPageTool.TryParseArguments(json, out _, out error),
                _ => throw new InvalidOperationException("Unknown fixture tool")
            };
            Assert.False(accepted);
            Assert.False(string.IsNullOrWhiteSpace(error));
            Assert.True(TextBounds.IsPersistable(error!));
            Assert.InRange(error!.Length, 1, 500);
        }
    }

    [Theory]
    [InlineData("{\"untrusted\\u0000key\":true}")]
    [InlineData("{\"\\ud800\":true}")]
    public void InteractiveToolRejectsForeignFieldsWithPersistableDiagnostic(string json)
    {
        Assert.False(ExecInteractiveTool.TryParseArguments(json, out _, out var error));
        Assert.False(string.IsNullOrWhiteSpace(error));
        Assert.True(TextBounds.IsPersistable(error!));
    }

    [Theory]
    [InlineData(FileTools.ListName)]
    [InlineData(FileTools.SearchName)]
    [InlineData(FileTools.ReadName)]
    [InlineData(FileTools.EditName)]
    [InlineData(FileTools.CreateName)]
    public void UnknownFileArgumentKeysCannotPutDecodedNulInDurableFailure(string tool)
    {
        const string json = "{\"untrusted\\u0000key\":true}";
        string? error;
        var accepted = tool switch
        {
            FileTools.ListName => FileTools.TryParseListArguments(json, out _, out error),
            FileTools.SearchName => FileTools.TryParseSearchArguments(json, out _, out error),
            FileTools.ReadName => FileTools.TryParseReadArguments(json, out _, out error),
            FileTools.EditName => FileTools.TryParseEditArguments(json, out _, out error),
            FileTools.CreateName => FileTools.TryParseCreateArguments(json, out _, out error),
            _ => throw new InvalidOperationException("Unknown fixture tool")
        };
        Assert.False(accepted);
        Assert.False(string.IsNullOrWhiteSpace(error));
        Assert.True(TextBounds.IsPersistable(error!));
    }
    [Theory]
    [InlineData("yield_until", "{\"delay_seconds\":1,\"reason\":\"a\\u0000b\"}")]
    [InlineData("exec_history", "{\"contains\":\"a\\u0000b\"}")]
    [InlineData("cron_edit", "{\"action\":\"create\",\"prompt\":\"a\\u0000b\",\"interval_seconds\":60,\"max_run_duration_seconds\":60,\"isolated\":true}")]
    public void NulInDurableOrSqlBoundTextIsAnArgumentFailure(string tool, string json)
    {
        var accepted = tool switch
        {
            "yield_until" => YieldUntilTool.TryParseArguments(json, out _, out _),
            "exec_history" => ExecHistoryTool.TryParseArguments(json, out _, out _),
            "cron_edit" => CronTools.TryParseEditArguments(json, out _, out _),
            _ => throw new ArgumentOutOfRangeException(nameof(tool))
        };
        Assert.False(accepted);
    }

    [Theory]
    [InlineData("資料😀")]
    [InlineData("literal \\u0000 text")]
    public void PersistableTextIsNeitherRepairedNorOverRejected(string text)
    {
        var reason = System.Text.Json.JsonSerializer.Serialize(new { delay_seconds = 1, reason = text });
        Assert.True(YieldUntilTool.TryParseArguments(reason, out var timer, out var timerError), timerError);
        Assert.Equal(text, timer!.Reason);
        var search = System.Text.Json.JsonSerializer.Serialize(new { contains = text });
        Assert.True(ExecHistoryTool.TryParseArguments(search, out var history, out var historyError), historyError);
        Assert.Equal(text, history!.Contains);
        var schedule = System.Text.Json.JsonSerializer.Serialize(new
        {
            action = "create",
            prompt = text,
            interval_seconds = 60,
            max_run_duration_seconds = 60,
            isolated = true
        });
        Assert.True(CronTools.TryParseEditArguments(schedule, out var cron, out var cronError), cronError);
        Assert.Equal(text, cron!.Prompt);
    }
}
