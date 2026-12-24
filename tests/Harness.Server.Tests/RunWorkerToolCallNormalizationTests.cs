using System.Net;
using System.Text.Json;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

// Central tool-call normalization through the real run loop: the provider's
// original call is what is replayed (in-run and after reconstruction), the
// normalized call is what executes and what provider_tool_name/arguments record,
// and the correction note reaches the model-facing tool result only.
public sealed partial class RunWorkerPostgreSqlTests
{
    private sealed record CorrectionAudit(string CallId, string Status, string ToolName, string Arguments,
        string? ReceivedName, string? ReceivedArguments, string? Note, string Result, string? Command);

    private static async Task<CorrectionAudit[]> ReadCorrectionAuditAsync(string connectionString, Guid runId)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = new NpgsqlCommand("""
            SELECT provider_call_id, status, provider_tool_name, provider_arguments_json,
                   provider_received_tool_name, provider_received_arguments_json, provider_correction_note,
                   provider_result_content, command
            FROM tool_executions WHERE run_id=@run ORDER BY sequence;
            """, connection);
        command.Parameters.AddWithValue("run", runId);
        await using var reader = await command.ExecuteReaderAsync(TestContext.Current.CancellationToken);
        var rows = new List<CorrectionAudit>();
        while (await reader.ReadAsync(TestContext.Current.CancellationToken))
            rows.Add(new(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetString(4), reader.IsDBNull(5) ? null : reader.GetString(5),
                reader.IsDBNull(6) ? null : reader.GetString(6), reader.GetString(7),
                reader.IsDBNull(8) ? null : reader.GetString(8)));
        return rows.ToArray();
    }

    private static string ToolMessageContent(JsonElement request, string callId) => Assert.Single(
        request.GetProperty("messages").EnumerateArray(), message => message.GetProperty("role").GetString() == "tool"
            && message.GetProperty("tool_call_id").GetString() == callId).GetProperty("content").GetString()!;

    /// <summary>One of RunWorkerPostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class RunWorkerToolCallNormalizationCases
    {
        // A server that passes a call on with whatever name the model wrote relies on this: the call is answered with an
        // error that names the closest tools, nothing runs, and the model corrects itself in the same run.
        [PostgreSqlFact]
        public async Task CallsOfToolsThatDoNotExistAreAnsweredAndTheRunGoesOn()
        {
            const string arguments = "{\"path\":\"notes.md\",\"content\":\"text\"}";
            string[] unknown = ["edit", "file_write", "launch_rocket"];
            var fixture = await CreateFixture();
            try
            {
                var requests = new List<JsonElement>();
                using var client = new HttpClient(new StubHandler(async request =>
                {
                    using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
                    requests.Add(body.RootElement.Clone());
                    var step = requests.Count - 1;
                    return Sse(HttpStatusCode.OK, step < unknown.Length ? ToolStream($"unknown_{step}", unknown[step], arguments)
                        : step == unknown.Length ? ToolStream("create", FileTools.CreateName, arguments) : TextStream("Written."));
                }));
                var (executor, metrics, label) = TextualCallProvider(ProviderTypes.TensorFold, client);
                var workspace = Workspace(fixture);
                await ExecuteClaimedRunAsync(fixture.ConnectionString, null, workspace, client,
                    await ClaimForProviderAsync(fixture, ProviderTypes.TensorFold),
                    providerTurnExecutor: executor, providerPromptMetrics: metrics, providerDisplayName: label);

                Assert.Equal(unknown.Length + 2, requests.Count);
                for (var step = 0; step < unknown.Length; step++)
                {
                    var next = requests[step + 1];
                    Assert.Equal(unknown[step], ReplayCall(next, $"unknown_{step}").GetProperty("function").GetProperty("name").GetString());
                    Assert.Contains($"requested unknown tool '{unknown[step]}'", ToolMessageContent(next, $"unknown_{step}"), StringComparison.Ordinal);
                }
                Assert.Contains("Closest advertised tools: ", ToolMessageContent(requests[1], "unknown_0"), StringComparison.Ordinal);
                Assert.Contains("file_edit", ToolMessageContent(requests[1], "unknown_0"), StringComparison.Ordinal);
                Assert.Contains("file_create", ToolMessageContent(requests[2], "unknown_1"), StringComparison.Ordinal);
                Assert.Equal("text", await File.ReadAllTextAsync(
                    Path.Combine(workspace.EnsureAgentWorkspace(fixture.UserId, fixture.AgentId), "notes.md"), TestContext.Current.CancellationToken));
                Assert.Equal("succeeded", (await ReadState(fixture.ConnectionString, fixture.RunId, fixture.ConversationId)).Status);
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }

        [PostgreSqlFact]
        public async Task CorrectedCallsExecuteNormalizedPersistOriginalsAndReplayTheNoteAcrossRuns()
        {
            var fixture = await CreateFixture();
            try
            {
                const string browserName = "Playwright-Page";
                const string browserArguments = "{\"action\":\" Snapshot\",\"depth\":\"3\",\"boxes\":\"true\"}";
                const string readArguments = "{ \"path\": \"normalized.txt\", \"start_line\": \"1\" }";
                const string plainArguments = "{\"command\":\"printf plain\"}";
                const string rejectedName = "memory_edits";
                const string rejectedArguments = "{\"id\":\"memory:1\"}";
                var ids = new[] { "corr_browser", "corr_read", "plain_exec", "rejected_near_miss" };
                var names = new[] { browserName, FileTools.ReadName, ExecTool.Name, rejectedName };
                var arguments = new[] { browserArguments, readArguments, plainArguments, rejectedArguments };
                var workspace = Workspace(fixture);
                await File.WriteAllTextAsync(Path.Combine(workspace.EnsureAgentWorkspace(fixture.UserId, fixture.AgentId), "normalized.txt"),
                    "normalized content\n", TestContext.Current.CancellationToken);
                var runtime = new RecordingExecRuntime(workspace);
                var requests = new List<JsonElement>();
                using var client = new HttpClient(new StubHandler(async request =>
                {
                    using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
                    requests.Add(body.RootElement.Clone());
                    return requests.Count == 1
                        ? Sse(HttpStatusCode.OK, ToolCallsStream(ids.Select((id, index) => new
                        {
                            index,
                            id,
                            type = "function",
                            function = new { name = names[index], arguments = arguments[index] }
                        })))
                        : Sse(HttpStatusCode.OK, TextStream("Corrected calls handled."));
                }));
                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;
                await ExecuteClaimedRunAsync(fixture.ConnectionString, null, workspace, client, claim,
                    providerContextService: CreateProviderContextService(), execRuntime: runtime);
                Assert.Equal(2, requests.Count);

                // Execution used the normalized form.
                var browser = Assert.Single(runtime.PlaywrightCalls).Arguments;
                Assert.Equal("snapshot", browser.Action);
                Assert.Equal(3, browser.Depth);
                Assert.True(browser.Boxes);
                Assert.Equal(1, runtime.CallCount);

                // Durable audit: executed form in the existing columns, originals beside them.
                var audit = await ReadCorrectionAuditAsync(fixture.ConnectionString, fixture.RunId);
                Assert.Equal(ids, audit.Select(row => row.CallId));
                Assert.Equal(new[] { "succeeded", "succeeded", "succeeded", "malformed_arguments" }, audit.Select(row => row.Status));
                Assert.Equal(PlaywrightPageTool.Name, audit[0].ToolName);
                Assert.Equal("{\"action\":\"snapshot\",\"depth\":3,\"boxes\":true}", audit[0].Arguments);
                Assert.Equal(browserName, audit[0].ReceivedName);
                Assert.Equal(browserArguments, audit[0].ReceivedArguments);
                Assert.Equal("playwright snapshot", audit[0].Command);
                Assert.Equal(FileTools.ReadName, audit[1].ToolName);
                Assert.Equal("{\"path\":\"normalized.txt\",\"start_line\":1}", audit[1].Arguments);
                Assert.Null(audit[1].ReceivedName);
                Assert.Equal(readArguments, audit[1].ReceivedArguments);
                Assert.Equal((ExecTool.Name, plainArguments, (string?)null, (string?)null, (string?)null),
                    (audit[2].ToolName, audit[2].Arguments, audit[2].ReceivedName, audit[2].ReceivedArguments, audit[2].Note));
                // A near miss whose arguments do not validate is not run and keeps its received identity.
                Assert.Equal((rejectedName, rejectedArguments, (string?)null, (string?)null, (string?)null),
                    (audit[3].ToolName, audit[3].Arguments, audit[3].ReceivedName, audit[3].ReceivedArguments, audit[3].Note));
                using (var rejected = JsonDocument.Parse(audit[3].Result))
                    Assert.Contains("'memory_edit' was not run", rejected.RootElement.GetProperty("error").GetString(), StringComparison.Ordinal);
                // Model-facing error JSON keeps corrective quotes readable.
                Assert.DoesNotContain("\\u0027", audit[3].Result, StringComparison.Ordinal);
                Assert.Contains("tool name 'playwright_page' (not 'Playwright-Page')", audit[0].Note, StringComparison.Ordinal);
                Assert.Contains("depth as JSON 3 (not the string \"3\")", audit[0].Note, StringComparison.Ordinal);
                Assert.Contains("action \"snapshot\" (not \" Snapshot\")", audit[0].Note, StringComparison.Ordinal);
                Assert.Contains("start_line as JSON 1 (not the string \"1\")", audit[1].Note, StringComparison.Ordinal);
                // The stored tool result is the tool's own output; the note is model-facing only.
                Assert.All(audit, row => Assert.DoesNotContain(ToolCallNormalizer.NoteProperty, row.Result, StringComparison.Ordinal));

                // In-run provider translation replays the original calls; results carry the note.
                void AssertModelFacing(JsonElement request)
                {
                    for (var index = 0; index < ids.Length; index++)
                    {
                        var function = ReplayCall(request, ids[index]).GetProperty("function");
                        Assert.Equal(names[index], function.GetProperty("name").GetString());
                        Assert.Equal(arguments[index], function.GetProperty("arguments").GetString());
                    }
                    for (var index = 0; index < 2; index++)
                    {
                        using var result = JsonDocument.Parse(ToolMessageContent(request, ids[index]));
                        Assert.Equal(audit[index].Note, result.RootElement.GetProperty(ToolCallNormalizer.NoteProperty).GetString());
                        Assert.Equal(ToolCallNormalizer.WithNote(audit[index].Result, audit[index].Note!), ToolMessageContent(request, ids[index]));
                    }
                    Assert.Equal(audit[2].Result, ToolMessageContent(request, ids[2]));
                    Assert.Equal(audit[3].Result, ToolMessageContent(request, ids[3]));
                }
                AssertModelFacing(requests[1]);

                // Reconstruction from durable history replays the same originals and notes.
                var continuedId = await QueueToolReplayContinuationAsync(fixture);
                var continuedClaim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;
                Assert.Equal(continuedId, continuedClaim.Id);
                await ExecuteClaimedRunAsync(fixture.ConnectionString, null, workspace, client, continuedClaim,
                    providerContextService: CreateProviderContextService(), execRuntime: runtime);
                Assert.Equal(3, requests.Count);
                AssertModelFacing(requests[2]);
                foreach (var id in ids)
                {
                    Assert.Equal(ReplayCall(requests[1], id).GetRawText(), ReplayCall(requests[2], id).GetRawText());
                    Assert.Equal(ToolMessageContent(requests[1], id), ToolMessageContent(requests[2], id));
                }
                Assert.Single(runtime.PlaywrightCalls);
                Assert.Equal(1, runtime.CallCount);
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }

        [PostgreSqlFact]
        public async Task OversizedArgumentsBecomeAnActionableReceiptInsteadOfFailingTheRun()
        {
            var fixture = await CreateFixture();
            try
            {
                var oversized = JsonSerializer.Serialize(new { path = "big.md", content = new string('x', 70_000) });
                var requests = new List<JsonElement>();
                using var client = new HttpClient(new StubHandler(async request =>
                {
                    using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
                    requests.Add(body.RootElement.Clone());
                    return requests.Count == 1
                        ? Sse(HttpStatusCode.OK, ToolStream("too_big", FileTools.CreateName, oversized))
                        : Sse(HttpStatusCode.OK, TextStream("Will split the file."));
                }));
                var workspace = Workspace(fixture);
                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;
                await ExecuteClaimedRunAsync(fixture.ConnectionString, null, workspace, client, claim,
                    providerContextService: CreateProviderContextService(), execRuntime: new RecordingExecRuntime(workspace));

                Assert.Equal("succeeded", (await ReadState(fixture.ConnectionString, fixture.RunId, fixture.ConversationId)).Status);
                Assert.False(File.Exists(Path.Combine(workspace.EnsureAgentWorkspace(fixture.UserId, fixture.AgentId), "big.md")));
                var row = Assert.Single(await ReadCorrectionAuditAsync(fixture.ConnectionString, fixture.RunId));
                Assert.Equal(("malformed_arguments", FileTools.CreateName), (row.Status, row.ToolName));
                var placeholder = HarnessToolCall.OversizedArgumentsPlaceholder(System.Text.Encoding.UTF8.GetByteCount(oversized));
                Assert.Equal(placeholder, row.Arguments);
                Assert.Null(row.ReceivedArguments);
                using (var stored = JsonDocument.Parse(row.Result))
                    Assert.Contains("content at most 61440 characters", stored.RootElement.GetProperty("error").GetString(), StringComparison.Ordinal);
                // The placeholder is not an object, so replay uses the existing safe projection.
                Assert.Equal(row.Result, AssertInvalidToolReplay(requests[1], "too_big", placeholder, FileTools.CreateName));
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }

        [PostgreSqlFact]
        public async Task NativeOversizedArgumentsPersistOnlyTheOmissionAndDoNotExecuteOrFailSiblingCalls()
        {
            var fixture = await CreateFixture();
            try
            {
                await ConfigureCodexProvider(fixture);
                var workspace = Workspace(fixture);
                var runtime = new RecordingExecRuntime(workspace);
                const int receivedBytes = 80_033;
                var placeholder = HarnessToolCall.OversizedArgumentsPlaceholder(receivedBytes);
                var requests = new List<HarnessTurnRequest>();
                var executor = new DelegateTurnExecutor(async (_, request, cancellationToken) =>
                {
                    requests.Add(request);
                    if (requests.Count == 1)
                    {
                        var failed = await request.OrderedToolCallback!(new HarnessToolInvocation(
                            new HarnessToolCall("native-too-big", FileTools.CreateName, placeholder)
                            { OversizedArgumentBytes = receivedBytes },
                            [new(false, "Preparing the file.")]), cancellationToken);
                        Assert.False(failed.Success);
                        Assert.Contains($"{receivedBytes} bytes", failed.Content, StringComparison.Ordinal);
                        Assert.Contains("no tool ran", failed.Content, StringComparison.Ordinal);
                        Assert.Contains("content at most 61440 characters", failed.Content, StringComparison.Ordinal);
                        var sibling = await request.OrderedToolCallback!(new HarnessToolInvocation(
                            new HarnessToolCall("native-valid", ExecTool.Name, "{\"command\":\"printf native-ok\"}"),
                            []), cancellationToken);
                        Assert.True(sibling.Success);
                    }
                    return new HarnessTurnResult("thread-native-bound", "turn-native-bound", "Will split the file.",
                        null, [], new HarnessTurnUsage(null, null, null), HarnessFinishReason.Completed);
                });
                using var client = new HttpClient(new StubHandler(_ => throw new InvalidOperationException("Native run must not use HTTP.")));
                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;
                await ExecuteClaimedRunAsync(fixture.ConnectionString, null, workspace, client, claim,
                    providerTurnExecutor: executor,
                    providerCapabilities: ProviderCapabilities.NativeContinuation | ProviderCapabilities.InlineToolExecution,
                    execRuntime: runtime);

                Assert.Equal("succeeded", (await ReadState(fixture.ConnectionString, fixture.RunId, fixture.ConversationId)).Status);
                Assert.Equal(1, runtime.CallCount);
                var rows = await ReadCorrectionAuditAsync(fixture.ConnectionString, fixture.RunId);
                Assert.Equal(["malformed_arguments", "succeeded"], rows.Select(row => row.Status));
                Assert.Equal(placeholder, rows[0].Arguments);
                Assert.Null(rows[0].ReceivedArguments);
                Assert.Null(rows[0].Note);

                // An established native thread receives only new input. Invalidate
                // its fingerprint to exercise a fresh thread's durable history replay.
                await using (var connection = new NpgsqlConnection(fixture.ConnectionString))
                {
                    await connection.OpenAsync(TestContext.Current.CancellationToken);
                    await using var invalidate = new NpgsqlCommand("""
                        UPDATE execution_scopes SET provider_continuation_fingerprint=repeat('0', 64)
                        WHERE conversation_id=@conversation AND kind='ordinary';
                        """, connection);
                    invalidate.Parameters.AddWithValue("conversation", fixture.ConversationId);
                    Assert.Equal(1, await invalidate.ExecuteNonQueryAsync(TestContext.Current.CancellationToken));
                }
                var continuedId = await QueueToolReplayContinuationAsync(fixture);
                var continuedClaim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;
                Assert.Equal(continuedId, continuedClaim.Id);
                await ExecuteClaimedRunAsync(fixture.ConnectionString, null, workspace, client, continuedClaim,
                    providerTurnExecutor: executor,
                    providerCapabilities: ProviderCapabilities.NativeContinuation | ProviderCapabilities.InlineToolExecution,
                    execRuntime: runtime);
                var replayed = Assert.Single(requests[1].Messages.SelectMany(message => message.ToolCalls ?? []),
                    call => call.CallId == "native-too-big");
                Assert.Equal("{}", replayed.ArgumentsJson);
                using var result = JsonDocument.Parse(Assert.Single(requests[1].Messages,
                    message => message.ToolCallId == "native-too-big").Content!);
                Assert.Equal(placeholder, result.RootElement.GetProperty("harnessReplay").GetProperty("receivedArguments").GetString());
                Assert.Equal(rows[0].Result, result.RootElement.GetProperty("receivedResult").GetString());
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }

        [PostgreSqlFact]
        public async Task CorrectedAskUserStoresArgumentsThatTheQuestionProjectionsReparse()
        {
            var fixture = await CreateFixture();
            try
            {
                const string received = "{\"prompt\":\"Deploy where?\",\"choices\":[{\"label\":\"Staging\"},{\"label\":\"Production\"}],\"allow_custom_response\":\"true\"}";
                using var client = new HttpClient(new StubHandler(_ => Task.FromResult(
                    Sse(HttpStatusCode.OK, ToolStream("ask_corrected", "Ask-User", received)))));
                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;
                await ExecuteClaimedRunAsync(fixture.ConnectionString, null, Workspace(fixture), client, claim,
                    providerContextService: CreateProviderContextService());

                var row = Assert.Single(await ReadCorrectionAuditAsync(fixture.ConnectionString, fixture.RunId));
                Assert.Equal(("succeeded", AskUserTool.Name, "Ask-User", received), (row.Status, row.ToolName, row.ReceivedName, row.ReceivedArguments));
                // UI read models and channel delivery both re-parse the stored arguments.
                var question = AskUserTool.ProjectQuestion(Guid.NewGuid(), row.ToolName, row.Status, row.Arguments);
                Assert.NotNull(question);
                Assert.True(question.AllowCustomResponse);
                Assert.Equal(new[] { "Staging", "Production" }, question.Choices.Select(choice => choice.Label));
                Assert.Null(AskUserTool.ProjectQuestion(Guid.NewGuid(), row.ToolName, row.Status, received));
                Assert.NotNull(await ReadPendingQuestionId(fixture.ConnectionString, fixture.ConversationId));
                Assert.EndsWith("You may instead reply with a custom response.",
                    (await ReadState(fixture.ConnectionString, fixture.RunId, fixture.ConversationId)).Messages[^1], StringComparison.Ordinal);
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }

        [PostgreSqlFact]
        public async Task NativeCallbacksReturnTheNoteAndPersistTheReceivedCall()
        {
            var fixture = await CreateFixture();
            try
            {
                await ConfigureCodexProvider(fixture);
                var workspace = Workspace(fixture);
                var runtime = new RecordingExecRuntime(workspace);
                var results = new List<HarnessToolResult>();
                var executor = new DelegateTurnExecutor(async (_, request, cancellationToken) =>
                {
                    results.Add(await request.OrderedToolCallback!(new(new HarnessToolCall("native_corrected", "Playwright_Page",
                        "{\"action\":\"STATUS\"}"), []), cancellationToken));
                    results.Add(await request.OrderedToolCallback!(new(new HarnessToolCall("native_unknown", "file_write",
                        "{\"path\":\"a.txt\",\"content\":\"x\"}"), []), cancellationToken));
                    return new HarnessTurnResult("thread-normalized", "turn-normalized", "Done.", null, [],
                        new HarnessTurnUsage(null, null, null), HarnessFinishReason.Completed);
                });
                using var client = new HttpClient(new StubHandler(_ =>
                    throw new InvalidOperationException("Native run used the HTTP transport.")));
                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;
                await ExecuteClaimedRunAsync(fixture.ConnectionString, null, workspace, client, claim,
                    providerTurnExecutor: executor,
                    providerCapabilities: ProviderCapabilities.NativeContinuation | ProviderCapabilities.InlineToolExecution,
                    execRuntime: runtime);

                Assert.Equal("status", Assert.Single(runtime.PlaywrightCalls).Arguments.Action);
                Assert.True(results[0].Success);
                using (var content = JsonDocument.Parse(results[0].Content))
                    Assert.Contains("action \"status\" (not \"STATUS\")",
                        content.RootElement.GetProperty(ToolCallNormalizer.NoteProperty).GetString(), StringComparison.Ordinal);
                Assert.False(results[1].Success);
                Assert.Contains("Closest advertised tools: file_create", results[1].Content, StringComparison.Ordinal);

                var audit = await ReadCorrectionAuditAsync(fixture.ConnectionString, fixture.RunId);
                Assert.Equal(PlaywrightPageTool.Name, audit[0].ToolName);
                Assert.Equal("{\"action\":\"status\"}", audit[0].Arguments);
                Assert.Equal("Playwright_Page", audit[0].ReceivedName);
                Assert.Equal("{\"action\":\"STATUS\"}", audit[0].ReceivedArguments);
                Assert.Equal(ToolCallNormalizer.WithNote(audit[0].Result, audit[0].Note!), results[0].Content);
                Assert.Equal(("file_write", "malformed_arguments", (string?)null), (audit[1].ToolName, audit[1].Status, audit[1].ReceivedName));
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }

        [PostgreSqlFact]
        public async Task CorrectionColumnsFollowTheExecutionAndRetirementContract()
        {
            var fixture = await CreateFixture();
            try
            {
                var workspace = Workspace(fixture);
                var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;
                using var finalClient = new HttpClient(new StubHandler(async request =>
                {
                    var body = await request.Content!.ReadAsStringAsync();
                    return body.Contains("retire_corrected", StringComparison.Ordinal)
                        ? Sse(HttpStatusCode.OK, TextStream("Done."))
                        : Sse(HttpStatusCode.OK, ToolStream("retire_corrected", "Exec",
                            "{\"command\":\"printf retired\",\"timeout_seconds\":\"5\"}"));
                }));
                await ExecuteClaimedRunAsync(fixture.ConnectionString, null, workspace, finalClient, claim,
                    providerContextService: CreateProviderContextService(), execRuntime: new RecordingExecRuntime(workspace));
                var row = Assert.Single(await ReadCorrectionAuditAsync(fixture.ConnectionString, fixture.RunId));
                Assert.Equal(("succeeded", ExecTool.Name, "Exec"), (row.Status, row.ToolName, row.ReceivedName));

                await using var connection = new NpgsqlConnection(fixture.ConnectionString);
                await connection.OpenAsync(TestContext.Current.CancellationToken);
                // A malformed (unexecuted) row cannot claim a correction.
                await using (var invalid = new NpgsqlCommand(
                    "UPDATE tool_executions SET status='malformed_arguments', command=NULL, error='x', exit_code=NULL WHERE run_id=@run",
                    connection))
                {
                    invalid.Parameters.AddWithValue("run", fixture.RunId);
                    Assert.Equal("tool_executions_provider_correction_check", (await Assert.ThrowsAsync<PostgresException>(
                        () => invalid.ExecuteNonQueryAsync(TestContext.Current.CancellationToken))).ConstraintName);
                }
                // Retirement removes raw received arguments and the note with the raw payload.
                var compactedAt = DateTime.UtcNow.AddDays(-200);
                await using (var summarize = new NpgsqlCommand("""
                    UPDATE tool_executions SET provider_pair_summary='Ran printf.', provider_pair_summarized_at=@at,
                        provider_pair_compacted_at=@at WHERE run_id=@run
                    """, connection))
                {
                    summarize.Parameters.AddWithValue("run", fixture.RunId);
                    summarize.Parameters.AddWithValue("at", compactedAt);
                    await summarize.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
                }
                await ToolPairCompactionMaintenance.RetireExpiredRawPayloadsAsync(fixture.ConnectionString, fixture.UserId,
                    fixture.ConversationId, DateTime.UtcNow, TestContext.Current.CancellationToken);
                await using var read = new NpgsqlCommand("""
                    SELECT provider_arguments_json IS NULL, provider_received_arguments_json IS NULL,
                           provider_correction_note IS NULL, provider_received_tool_name, raw_payload_retired_at IS NOT NULL
                    FROM tool_executions WHERE run_id=@run
                    """, connection);
                read.Parameters.AddWithValue("run", fixture.RunId);
                await using var reader = await read.ExecuteReaderAsync(TestContext.Current.CancellationToken);
                Assert.True(await reader.ReadAsync(TestContext.Current.CancellationToken));
                Assert.Equal((true, true, true, "Exec", true),
                    (reader.GetBoolean(0), reader.GetBoolean(1), reader.GetBoolean(2), reader.GetString(3), reader.GetBoolean(4)));
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }
    }
}
