using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

// What a tool result costs the conversation that keeps it (review/feature-audit-20261111/tools.md): a result carries
// what the call produced, not fields that are null or the same for every call.
public sealed class ToolResultShapeTests : IDisposable
{
    private readonly string _workspace = Directory.CreateTempSubdirectory("harness-result-shape-").FullName;

    public void Dispose() => Directory.Delete(_workspace, recursive: true);

    private static readonly ExecTool.ExecEnvironment Environment =
        new("/bin/bash", "/w/.tools/bin:/usr/bin", "/w/.home", "C", "C", "Etc/UTC", "noninteractive", "/w/.tmp", "/w/.tmp");

    private static string[] Names(JsonElement value) => value.EnumerateObject().Select(property => property.Name).ToArray();

    [Fact]
    public void ExecResultOfACommandThatRanIsItsStatusExitCodeAndOutput()
    {
        var result = new ExecTool.ExecResult("succeeded", "hi\n", "", 0, null, StdoutByteCount: 3, Environment: Environment,
            ProcessSettlementConfirmed: true);
        Assert.Equal("""{"status":"succeeded","exit_code":0,"stdout":"hi\n","stderr":""}""", ExecTool.ProviderContent(result));
        // A failing test run is not a failure to run: no environment either.
        using var failed = JsonDocument.Parse(ExecTool.ProviderContent(result with { Status = "failed", ExitCode = 1, Stderr = "boom\n" }));
        Assert.Equal(["status", "exit_code", "stdout", "stderr"], Names(failed.RootElement));
    }

    [Theory]
    [InlineData("failed", 127)]
    [InlineData("failed", 126)]
    [InlineData("execution_failed", null)]
    public void ExecResultOfACommandThatCouldNotRunDescribesTheShell(string status, int? exitCode)
    {
        var result = new ExecTool.ExecResult(status, "", "bash: nope: command not found\n", exitCode, status == "failed" ? null : "Process could not be started.",
            Environment: Environment, ProcessSettlementConfirmed: true);
        using var payload = JsonDocument.Parse(ExecTool.ProviderContent(result));
        Assert.Equal("/w/.tools/bin:/usr/bin", payload.RootElement.GetProperty("environment").GetProperty("path").GetString());
        Assert.Equal("/w", payload.RootElement.GetProperty("execution").GetProperty("initial_cwd").GetString());
        Assert.Equal(status == "failed", !payload.RootElement.TryGetProperty("error", out _));
    }

    [Fact]
    public void ExecResultReportsCountsOnlyForACutStreamAndSettlementOnlyWhenUnconfirmed()
    {
        var result = new ExecTool.ExecResult("succeeded", "head…tail", "", 0, null, StdoutByteCount: 100_000, StdoutTruncated: true,
            StdoutSpilled: true, StdoutSpillPath: ".harness/exec-output/id/stdout.log", Environment: Environment);
        using var payload = JsonDocument.Parse(ExecTool.ProviderContent(result));
        Assert.Equal(["status", "process_settlement_confirmed", "exit_code", "stdout", "stderr", "stdout_bytes", "stdout_truncated",
            "stdout_spilled", "stdout_spill_path"], Names(payload.RootElement));
        Assert.False(payload.RootElement.GetProperty("process_settlement_confirmed").GetBoolean());
        Assert.Equal(100_000, payload.RootElement.GetProperty("stdout_bytes").GetInt64());
    }

    [Fact]
    public async Task FileReadResultHasNoNullsEchoesOrConstantAccounting()
    {
        var token = TestContext.Current.CancellationToken;
        await File.WriteAllTextAsync(Path.Combine(_workspace, "app.py"), "def main():\n    pass\n", token);
        Assert.True(FileTools.TryParseReadArguments("""{"path":"app.py"}""", out var read, out _));
        using var whole = JsonDocument.Parse(FileTools.ProviderContent(await FileTools.ReadAsync(read!, _workspace, token)));
        Assert.Equal(["outcome", "code", "path", "encoding", "content", "returned_start_line", "returned_end_line", "has_more", "metadata"],
            Names(whole.RootElement));
        Assert.Equal(["size_bytes", "sha256", "total_lines", "final_newline"], Names(whole.RootElement.GetProperty("metadata")));

        // A byte read keeps its byte offsets, and a missing file keeps its error.
        Assert.True(FileTools.TryParseReadArguments("""{"path":"app.py","encoding":"hex"}""", out var hex, out _));
        using var bytes = JsonDocument.Parse(FileTools.ProviderContent(await FileTools.ReadAsync(hex!, _workspace, token)));
        Assert.Equal(0, bytes.RootElement.GetProperty("returned_start_byte").GetInt32());
        Assert.True(bytes.RootElement.GetProperty("returned_end_byte").GetInt32() > 0);
        Assert.True(FileTools.TryParseReadArguments("""{"path":"missing.py"}""", out var missing, out _));
        using var absent = JsonDocument.Parse(FileTools.ProviderContent(await FileTools.ReadAsync(missing!, _workspace, token)));
        Assert.Equal("not_found", absent.RootElement.GetProperty("code").GetString());
        Assert.Contains("file_list", absent.RootElement.GetProperty("error").GetString());
        Assert.All(absent.RootElement.EnumerateObject(), property => Assert.NotEqual(JsonValueKind.Null, property.Value.ValueKind));
    }

    [Fact]
    public async Task FileEditReturnsTheEarlierHashOnlyWhereTheCallerNeedsIt()
    {
        var token = TestContext.Current.CancellationToken;
        var path = Path.Combine(_workspace, "edit.txt");
        await File.WriteAllTextAsync(path, "alpha\nbeta\n", token);
        var plain = await FileTools.EditAsync(new FileTools.EditFileArguments("edit.txt", [new("beta", "gamma")], null), _workspace, token);
        using (var payload = JsonDocument.Parse(FileTools.ProviderContent(plain)))
        {
            Assert.Equal("success", payload.RootElement.GetProperty("outcome").GetString());
            Assert.False(payload.RootElement.TryGetProperty("before_sha256", out _));
            Assert.Equal(plain.NewSha256, payload.RootElement.GetProperty("after_sha256").GetString());
            Assert.All(payload.RootElement.EnumerateObject(), property => Assert.NotEqual(JsonValueKind.Null, property.Value.ValueKind));
        }
        // A conflict names the current file by before_sha256 (its error text refers to it).
        var conflict = await FileTools.EditAsync(new FileTools.EditFileArguments("edit.txt", [new("beta", "delta")], null), _workspace, token);
        using (var payload = JsonDocument.Parse(FileTools.ProviderContent(conflict)))
        {
            Assert.Equal("missing_match", payload.RootElement.GetProperty("code").GetString());
            Assert.Equal(plain.NewSha256, payload.RootElement.GetProperty("before_sha256").GetString());
        }
    }

    [Fact]
    public void EventBatchNamesItsEventsAndTimesNotTheScheduler()
    {
        var wake = new ConversationWakeRecord(Guid.NewGuid(), "timer", "[Harness timer elapsed]\nReason: check the build", DateTime.UtcNow);
        var batch = ConversationWakeStore.BatchContent([wake], member: false);
        Assert.Matches(@"^\[Harness events: 1 ready; oldest ready \d{4}-\d\d-\d\dT\d\d:\d\d:\d\dZ; assembled \d{4}-\d\d-\d\dT\d\d:\d\d:\d\dZ\]\n", batch);
        Assert.Contains("none is dropped", batch);
        Assert.Contains(wake.Content, batch);
        Assert.EndsWith("Handle relevant events together; do not merely acknowledge them.", batch);
        Assert.DoesNotContain("Workers:", batch);
        Assert.DoesNotContain("scheduler poll", batch);
    }

    [Fact]
    public void AttachmentReceiptOfASubagentSaysTheUserDoesNotSeeIt()
    {
        var root = new Dictionary<string, object?> { ["status"] = "attached", ["delivery"] = "next_assistant_message" };
        AssistantAttachmentService.DescribeDelivery(root, subagent: false);
        Assert.Equal("next_assistant_message", root["delivery"]);
        Assert.False(root.ContainsKey("note"));

        var member = new Dictionary<string, object?>
        {
            ["status"] = "attached",
            ["delivery"] = "next_assistant_message",
            ["note"] = "Path was normalized."
        };
        AssistantAttachmentService.DescribeDelivery(member, subagent: true);
        Assert.Equal("subagent_message_only", member["delivery"]);
        Assert.Equal("Path was normalized. " + AssistantAttachmentService.SubagentDeliveryNote, member["note"]);
    }

    [Fact]
    public void InteractiveResultStatesTheTerminalOnlyWhenItStartsOrIsResized()
    {
        var result = new InteractiveResult(Guid.NewGuid(), "running", null, ">>> ", 0, 4, 4, false, 40, 120, DateTime.UtcNow, null, null);
        Assert.Equal(["session_id", "status", "output", "output_bytes", "has_more", "rows", "columns", "started_at"],
            ExecInteractiveTool.ToProviderPayload(result).Select(property => property.Key));
        Assert.Equal(["session_id", "status", "output", "output_bytes", "has_more"],
            ExecInteractiveTool.ToProviderPayload(result, describeTerminal: false).Select(property => property.Key));
        var ended = result with { Status = "exited", ExitCode = 0, CompletedAt = DateTime.UtcNow };
        Assert.Equal(["session_id", "status", "exit_code", "output", "output_bytes", "has_more", "completed_at"],
            ExecInteractiveTool.ToProviderPayload(ended, describeTerminal: false).Select(property => property.Key));
    }

    [Fact]
    public void JobForTheModelKeepsEveryFactAndDropsRestatedDefaults()
    {
        object Job(bool truncated, bool available) => new
        {
            job_id = Guid.NewGuid(),
            command = "npm test",
            status = "running",
            created_at = DateTime.UtcNow,
            started_at = (DateTime?)DateTime.UtcNow,
            completed_at = (DateTime?)null,
            exit_code = (int?)null,
            error = (string?)null,
            stdout_bytes = 12L,
            stderr_bytes = 0L,
            stdout_tail = "running\n",
            stderr_tail = "",
            stdout_tail_available = available,
            stderr_tail_available = true,
            stdout_tail_error = available ? null : "Tracked output path does not match this job; no output was read.",
            stderr_tail_error = (string?)null,
            stdout_truncated = truncated,
            stderr_truncated = false,
            stdout_path = ".harness/exec-jobs/c/j/stdout.log",
            stderr_path = ".harness/exec-jobs/c/j/stderr.log",
            steer_on_complete = false,
            scheduling = new { lane = "finite", state = "dispatched", service_ready = (bool?)null },
            completion_notice_at_read = JsonSerializer.Deserialize<JsonElement>("{\"kind\":\"not_queued\",\"at\":null,\"run_id\":null}")
        };
        var whole = ExecJobStore.ForModel(Job(truncated: false, available: true));
        Assert.Equal(["job_id", "command", "status", "created_at", "started_at", "stdout_bytes", "stderr_bytes", "stdout_tail", "stderr_tail",
            "stdout_path", "stderr_path", "scheduling", "completion_notice_at_read"], whole.Select(property => property.Key));
        // Readiness unknown is said by an explicit null (docs/execution.md), so that one stays.
        Assert.True(whole["scheduling"]!.AsObject().ContainsKey("service_ready"));
        Assert.Equal(["kind"], whole["completion_notice_at_read"]!.AsObject().Select(property => property.Key));

        var cut = ExecJobStore.ForModel(Job(truncated: true, available: true));
        Assert.True(cut["stdout_truncated"]!.GetValue<bool>());
        Assert.False(cut.ContainsKey("stderr_truncated"));

        var unread = ExecJobStore.ForModel(Job(truncated: false, available: false));
        Assert.False(unread["stdout_tail_available"]!.GetValue<bool>());
        Assert.Contains("no output was read", unread["stdout_tail_error"]!.GetValue<string>());
    }

    [Fact]
    public void PlaywrightResultWritesNoNullResultOrError()
    {
        using var ok = JsonDocument.Parse(JsonSerializer.Serialize(PlaywrightPageTool.ToProviderPayload(
            new PlaywrightPageResult("succeeded", "close", "default", null, null))));
        Assert.Equal(["status", "action", "session"], Names(ok.RootElement));
        using var failed = JsonDocument.Parse(JsonSerializer.Serialize(PlaywrightPageTool.ToProviderPayload(
            new PlaywrightPageResult("execution_failed", "click", "default", null, "target does not match any elements"))));
        Assert.Equal(["status", "action", "session", "error", "guidance"], Names(failed.RootElement));
    }
}
