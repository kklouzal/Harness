using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

// What a tool result costs the conversation that keeps it: a result carries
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
    public void AttachmentReceiptOfAnIsolatedMemberNamesTheMergeNotAPathItsParentCannotRead()
    {
        var conversation = Guid.NewGuid();
        var own = Path.Combine(Path.GetTempPath(), "owner", "projects", Guid.NewGuid().ToString("D"), "worktrees", conversation.ToString("D"));
        var parents = Path.Combine(Path.GetTempPath(), "owner", "projects", Guid.NewGuid().ToString("D"), "worktrees", Guid.NewGuid().ToString("D"));
        Assert.True(AssistantAttachmentService.OwnsWorktree(own, conversation));
        // A shared member works in its parent's worktree, a chat member in the agent workspace: both share the path.
        Assert.False(AssistantAttachmentService.OwnsWorktree(parents, conversation));
        Assert.False(AssistantAttachmentService.OwnsWorktree(Path.Combine(Path.GetTempPath(), "owner", "agents", conversation.ToString("D")), conversation));

        var isolated = new Dictionary<string, object?> { ["status"] = "attached", ["delivery"] = "next_assistant_message" };
        AssistantAttachmentService.DescribeDelivery(isolated, subagent: true, isolated: true);
        Assert.Equal("subagent_message_only", isolated["delivery"]);
        Assert.Equal(AssistantAttachmentService.IsolatedDeliveryNote, isolated["note"]);
        Assert.Contains("merges your branch", AssistantAttachmentService.IsolatedDeliveryNote);
        Assert.DoesNotContain("Give workspace_path", AssistantAttachmentService.IsolatedDeliveryNote);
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

    [Fact]
    public void MemoryEditReceiptSaysWhatWasQueued()
    {
        var id = Guid.NewGuid();
        using var remember = JsonDocument.Parse(MemoryTools.EditReceipt(MemoryEditAction.Remember, "pending", id));
        Assert.Equal(["queued", "action", "saved", "searchable_now", "curation_status", "id", "note"], Names(remember.RootElement));
        Assert.Equal("remember", remember.RootElement.GetProperty("action").GetString());
        Assert.True(remember.RootElement.GetProperty("saved").GetBoolean());
        foreach (var action in new[] { MemoryEditAction.Revise, MemoryEditAction.Forget })
        {
            using var later = JsonDocument.Parse(MemoryTools.EditReceipt(action, "pending", id));
            // Nothing is saved or removed until curation applies the request.
            Assert.False(later.RootElement.TryGetProperty("saved", out _));
            Assert.Equal(action.ToContractValue(), later.RootElement.GetProperty("action").GetString());
            Assert.False(later.RootElement.GetProperty("applied").GetBoolean());
            Assert.False(later.RootElement.GetProperty("searchable_now").GetBoolean());
            Assert.Contains("memory_get", later.RootElement.GetProperty("note").GetString());
            Assert.Equal(MemoryTools.StableId(id), later.RootElement.GetProperty("id").GetString());
        }
    }

    [Theory]
    [InlineData("remember", "pending", null, "Saved and searchable; not merged into a page yet")]
    [InlineData("remember", "failed", null, "Saved and searchable, but curation failed, so no page has it")]
    [InlineData("revise", "pending", null, "Nothing has changed yet")]
    [InlineData("forget", "processing", null, "Nothing has changed yet")]
    [InlineData("forget", "failed", null, "nothing has changed; send the request again")]
    [InlineData("remember", "curated", "not_retained", "Curation did not keep it")]
    [InlineData("forget", "curated", "removed", "memory_search finds what is stored now")]
    public void AMemoryRequestSaysWhereItStandsUntilAPageShowsIt(string action, string status, string? outcome, string note)
    {
        var id = Guid.NewGuid();
        var text = status == "curated" ? null : new string('x', MemoryTools.MaxSnippetLength + 10);
        using var result = JsonDocument.Parse(MemoryTools.RequestResult(new(id, action, status, false, text, outcome, [], null)));
        Assert.Contains(note, result.RootElement.GetProperty("note").GetString());
        var receipt = result.RootElement.GetProperty("receipt");
        // Only a saved fact is a memory; a waiting change shows what was asked for, bounded, and is no memory.
        Assert.Equal(action == "remember" && text is not null, result.RootElement.TryGetProperty("memory", out var memory));
        if (memory.ValueKind == JsonValueKind.Object) Assert.Equal(text, memory.GetProperty("content").GetString());
        Assert.Equal(action != "remember" && text is not null, receipt.TryGetProperty("request", out var request));
        if (request.ValueKind == JsonValueKind.String) Assert.InRange(request.GetString()!.Length, 1, MemoryTools.MaxSnippetLength + 1);
    }

    [Fact]
    public void ACuratedMemoryRequestNamesALargePageByIdAndSaysWhenItsPageIsGone()
    {
        MemoryEditQueue.MemoryReceiptPage large = new("big", Guid.NewGuid(), "Big", new string('x', 20_000), "The new line.");
        JsonElement Result(params MemoryEditQueue.MemoryReceiptPage[] pages) =>
            JsonDocument.Parse(MemoryTools.RequestResult(new(Guid.NewGuid(), "remember", "curated", false, null, "applied", pages, null))).RootElement;

        var one = Result(large);
        Assert.False(one.TryGetProperty("memory", out _));
        var named = Assert.Single(one.GetProperty("receipt").GetProperty("pages").EnumerateArray());
        Assert.Equal(MemoryTools.StableId(large.Id!.Value), named.GetProperty("id").GetString());
        Assert.Equal("The new line.", named.GetProperty("snippet").GetString());
        Assert.False(named.TryGetProperty("exists", out _));

        var gone = Result(new MemoryEditQueue.MemoryReceiptPage("merged"));
        Assert.False(Assert.Single(gone.GetProperty("receipt").GetProperty("pages").EnumerateArray()).GetProperty("exists").GetBoolean());
        Assert.Contains("no longer exists", gone.GetProperty("note").GetString());
    }

    [Fact]
    public void AFinishedOneShotIsShortInTheListAndWholeWhenAskedFor()
    {
        var ended = DateTime.UtcNow;
        var job = new CronJobRecord(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "Report.", 3600, 3600, false, true, ended.AddHours(1),
            false, 1, ended, ended, Guid.NewGuid(), "Provider", "model", null,
            new(Guid.NewGuid(), "failed", ended, ended, ended, "Out of quota.", ended, null, null), OneShotAdmitted: true);
        JsonElement Payload(bool full) => JsonSerializer.SerializeToElement(RunWorker.CronJobProviderPayload(job, full), ModelInputJson.EscapedWithoutNulls);
        Assert.Equal(["job_id", "revision", "prompt", "prompt_truncated", "one_shot", "finished_at", "last_run_status"], Names(Payload(full: false)));
        var whole = Payload(full: true);
        Assert.Equal(ended, whole.GetProperty("finished_at").GetDateTime());
        Assert.Equal("model", whole.GetProperty("model").GetString());
        Assert.False(whole.TryGetProperty("one_shot_admitted", out _));
        Assert.False(whole.TryGetProperty("next_run_at", out _));
    }

    [Fact]
    public void CronJobForTheModelStatesAnAdmittedOneShotAndAHold()
    {
        CronJobRecord Job(bool oneShotAdmitted = false, string? held = null) => new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            "Report.", 3600, 3600, false, oneShotAdmitted, DateTime.UtcNow.AddHours(1), false, 1, DateTime.UtcNow, DateTime.UtcNow,
            Guid.NewGuid(), "Provider", "model", null, null, Held: held, OneShotAdmitted: oneShotAdmitted);
        JsonElement Payload(CronJobRecord job) =>
            JsonSerializer.SerializeToElement(RunWorker.CronJobProviderPayload(job, fullPrompt: true), ModelInputJson.EscapedWithoutNulls);

        var ordinary = Payload(Job());
        Assert.True(ordinary.TryGetProperty("next_run_at", out _));
        Assert.False(ordinary.TryGetProperty("one_shot_admitted", out _));
        Assert.False(ordinary.TryGetProperty("on_hold", out _));

        var admitted = Payload(Job(oneShotAdmitted: true));
        Assert.False(admitted.TryGetProperty("next_run_at", out _));
        Assert.True(admitted.GetProperty("one_shot_admitted").GetBoolean());

        var held = Payload(Job(held: "provider"));
        Assert.Contains("provider is disabled", held.GetProperty("on_hold").GetString());
        Assert.True(held.TryGetProperty("next_run_at", out _));
        // A channel chosen in the Cron view is named as such, never by ID; an unreachable one says so.
        var chosen = new CronDeliveryBinding(Guid.NewGuid(), "Ops room", "ops", false, null);
        Assert.Equal("a channel chosen in the Cron view", Payload(Job() with { DeliveryBinding = chosen }).GetProperty("delivers_to").GetString());
        Assert.StartsWith("unavailable", Payload(Job() with { DeliveryBinding = chosen with { Unavailable = "This channel binding is disabled." } })
            .GetProperty("delivers_to").GetString());
    }

    [Fact]
    public void SkillLookupEmptyQueryNotesDoNotClaimASearchThatDidNotRun()
    {
        Assert.StartsWith("Searched for the current task", SkillLookupTool.EmptyQueryNote);
        Assert.DoesNotContain("Searched", SkillLookupTool.EmptyQueryNoSearchNote);
        Assert.Contains("{}", SkillLookupTool.EmptyQueryNoSearchNote);
    }

    [Fact]
    public void RuntimeRefusalsTellTheModelWhetherToRetryAndWhoActs()
    {
        var quarantined = RunWorker.RuntimeUnavailableNextStep(OwnerRuntimeUnavailableException.Quarantined);
        Assert.StartsWith("Do not retry", quarantined);
        Assert.Contains("Administrator", quarantined);
        Assert.Contains("Tell the user", quarantined);
        Assert.StartsWith("Do not retry", RunWorker.RuntimeUnavailableNextStep(OwnerRuntimeUnavailableException.AccountInactive));
        Assert.Contains("do not loop", RunWorker.RuntimeUnavailableNextStep(OwnerRuntimeUnavailableException.Capacity));
        Assert.Contains("starts it", RunWorker.RuntimeUnavailableNextStep(OwnerRuntimeUnavailableException.Stopped));
        foreach (var code in new[] { OwnerRuntimeUnavailableException.StartFailed, OwnerRuntimeUnavailableException.StorageUnavailable,
            OwnerRuntimeUnavailableException.NetworkPolicy })
            Assert.Contains("Administrator", RunWorker.RuntimeUnavailableNextStep(code));
    }

    // A multi-user conversation has no memory_get (MultiUserMemoryLookups): its receipts name no check that would be refused.
    [Fact]
    public void MemoryEditReceiptsNameMemoryGetOnlyWhereTheConversationHasIt()
    {
        var id = Guid.NewGuid();
        Assert.Contains("memory_get with this id shows", MemoryTools.EditReceipt(MemoryEditAction.Revise, "pending", id));
        Assert.Contains("memory_get with this id shows", MemoryTools.EditReceipt(MemoryEditAction.Remember, "pending", id));
        var blocked = MemoryTools.EditReceipt(MemoryEditAction.Forget, "pending", id, canRead: false);
        Assert.DoesNotContain("memory_get", blocked);
        Assert.Contains("Nothing has changed yet", blocked);
        Assert.Contains("This conversation cannot read memory back, so it cannot be checked from here.", blocked);
        Assert.DoesNotContain("memory_get", MemoryTools.EditReceipt(MemoryEditAction.Remember, "pending", id, canRead: false));
        Assert.Contains("memory_get", MemoryTools.EditFailure(canRead: true));
        Assert.DoesNotContain("memory_get", MemoryTools.EditFailure(canRead: false));
    }
}
