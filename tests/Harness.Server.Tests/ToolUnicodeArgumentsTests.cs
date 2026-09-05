using Xunit;

namespace Harness.Server.Tests;

public sealed class ToolUnicodeArgumentsTests
{
    [Theory]
    [InlineData("file_read", "{\"path\":\"\\uD800\"}")]
    [InlineData("file_edit", "{\"old_text\":\"\\uDFFF\"}")]
    [InlineData("file_create", "{\"content\":\"\\uD800\"}")]
    [InlineData("file_list", "{\"path\":\"\\uDFFF\"}")]
    [InlineData("file_search", "{\"query\":\"\\uD800\"}")]
    [InlineData("file_read", "{\"\\uD800\":true}")]
    [InlineData("exec", "{\"command\":\"\\uD800\"}")]
    [InlineData("exec", "{\"\\uDFFF\":true}")]
    [InlineData("exec_history", "{\"contains\":\"\\uD800\"}")]
    [InlineData("exec_history", "{\"since\":\"\\uDFFF\"}")]
    [InlineData("exec_history", "{\"status\":\"\\uD800\"}")]
    [InlineData("exec_history", "{\"\\uDFFF\":true}")]
    [InlineData("exec_status", "{\"job_id\":\"\\uD800\"}")]
    [InlineData("exec_status", "{\"\\uDFFF\":true}")]
    [InlineData("exec_cancel", "{\"job_id\":\"\\uD800\"}")]
    [InlineData("exec_cancel", "{\"\\uDFFF\":true}")]
    [InlineData("yield_until", "{\"delay_seconds\":1,\"reason\":\"\\uD800\"}")]
    [InlineData("yield_until", "{\"wake_at_utc\":\"\\uDFFF\",\"reason\":\"later\"}")]
    [InlineData("yield_until", "{\"\\uD800\":true}")]
    [InlineData("ask_user", "{\"prompt\":\"\\uD800\"}")]
    [InlineData("ask_user", "{\"\\uDFFF\":true}")]
    [InlineData("ask_user", "{\"prompt\":\"Pick\",\"choices\":[{\"label\":\"\\uD800\"},{\"label\":\"B\"}]}")]
    [InlineData("ask_user", "{\"prompt\":\"Pick\",\"choices\":[{\"label\":\"A\",\"description\":\"\\uDFFF\"},{\"label\":\"B\"}]}")]
    [InlineData("ask_user", "{\"prompt\":\"Pick\",\"choices\":[{\"\\uD800\":\"A\"},{\"label\":\"B\"}]}")]
    public void InvalidUnicodeReturnsAnArgumentFailure(string tool, string json)
    {
        Assert.False(Parse(tool, json, out var error));
        Assert.Contains("Unicode", error!, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("file_read", "{\"path\":\"資料😀.txt\"}")]
    [InlineData("file_edit", "{\"path\":\"資料.txt\",\"old_text\":\"😀\",\"new_text\":\"é\",\"expected_sha256\":\"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa\"}")]
    [InlineData("file_create", "{\"path\":\"資料.txt\",\"content\":\"\\uD83D\\uDE00\"}")]
    [InlineData("file_list", "{\"path\":\"資料😀\"}")]
    [InlineData("file_search", "{\"query\":\"資料😀\"}")]
    [InlineData("exec", "{\"command\":\"printf '資料😀'\"}")]
    [InlineData("exec_history", "{\"contains\":\"資料😀\"}")]
    [InlineData("exec_status", "{\"job_id\":\"2db0e150-92ee-439f-b819-073afafedbce\"}")]
    [InlineData("exec_cancel", "{\"job_id\":\"2db0e150-92ee-439f-b819-073afafedbce\"}")]
    [InlineData("yield_until", "{\"delay_seconds\":1,\"reason\":\"資料😀\"}")]
    [InlineData("ask_user", "{\"prompt\":\"資料😀?\",\"choices\":[{\"label\":\"é\"},{\"label\":\"😀\",\"description\":\"資料\"}]}")]
    public void ValidUnicodeAndOrdinaryIdentifiersRemainAccepted(string tool, string json)
    {
        Assert.True(Parse(tool, json, out var error), error);
        Assert.Null(error);
    }

    private static bool Parse(string tool, string json, out string? error) => tool switch
    {
        "file_read" => FileTools.TryParseReadArguments(json, out _, out error),
        "file_edit" => FileTools.TryParseEditArguments(json, out _, out error),
        "file_create" => FileTools.TryParseCreateArguments(json, out _, out error),
        "file_list" => FileTools.TryParseListArguments(json, out _, out error),
        "file_search" => FileTools.TryParseSearchArguments(json, out _, out error),
        "exec" => ExecTool.TryParseArguments(json, out _, out error),
        "exec_history" => ExecHistoryTool.TryParseArguments(json, out _, out error),
        "exec_status" => ExecStatusTool.TryParseArguments(json, out _, out error),
        "exec_cancel" => ExecCancelTool.TryParseArguments(json, out _, out error),
        "yield_until" => YieldUntilTool.TryParseArguments(json, out _, out error),
        "ask_user" => AskUserTool.TryParseArguments(json, out _, out error),
        _ => throw new ArgumentOutOfRangeException(nameof(tool))
    };
}
