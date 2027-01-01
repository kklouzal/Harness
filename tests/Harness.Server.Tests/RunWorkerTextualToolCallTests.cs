using System.Net;
using System.Text.Json;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

// A provider that returns a tool call as plain text (its parser rejected the
// envelope) must not end the run as a successful answer. Core keeps the reply,
// executes nothing from it, returns a bounded correction and continues; replay
// presents the same durable history to every OpenAI-compatible template.
public sealed partial class RunWorkerPostgreSqlTests
{
    private const string TextualReasoning = "I need to inspect the state and UI files.";

    private sealed record TextualTurnRow(string Kind, int RunSequence, string Content);

    private static async Task<TextualTurnRow[]> ReadRunOutputRowsAsync(string connectionString, Guid runId)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = new NpgsqlCommand("""
            SELECT role, run_sequence, content FROM messages WHERE run_id=@run
            UNION ALL SELECT 'reasoning', run_sequence, content FROM reasoning_messages WHERE run_id=@run
            ORDER BY 2;
            """, connection);
        command.Parameters.AddWithValue("run", runId);
        await using var reader = await command.ExecuteReaderAsync(TestContext.Current.CancellationToken);
        var rows = new List<TextualTurnRow>();
        while (await reader.ReadAsync(TestContext.Current.CancellationToken))
            rows.Add(new(reader.GetString(0), reader.GetInt32(1), reader.GetString(2)));
        return rows.ToArray();
    }

    private static async Task<(string Origin, string Receipt, int Start, int End)[]> ReadInputAppendsAsync(
        string connectionString, Guid runId)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = new NpgsqlCommand("""
            SELECT appended.origin, appended.receipt, appended.start_offset, appended.end_offset
            FROM conversation_input_appends appended
            JOIN messages message ON message.id=appended.message_id
            WHERE message.run_id=@run ORDER BY appended.start_offset;
            """, connection);
        command.Parameters.AddWithValue("run", runId);
        await using var reader = await command.ExecuteReaderAsync(TestContext.Current.CancellationToken);
        var rows = new List<(string, string, int, int)>();
        while (await reader.ReadAsync(TestContext.Current.CancellationToken))
            rows.Add((reader.GetString(0), reader.GetString(1), reader.GetInt32(2), reader.GetInt32(3)));
        return rows.ToArray();
    }

    private static (IProviderTurnExecutor Executor, IProviderPromptMetricsCapability Metrics, string Label)
        TextualCallProvider(string providerType, HttpClient client)
    {
        var factory = new FixedClientFactory(client);
        var discovery = ThinkingTestConfiguration.UnavailableMetadata();
        OpenAiCompatibleProviderAdapter adapter = providerType switch
        {
            ProviderTypes.Vllm => new VllmProviderAdapter(CreateProviderContextService(), new ProviderStatusProbe(factory),
                new OpenAiChatTransport(factory, discovery), new OpenAiEmbeddingTransport(factory), new LlamaCppRerankTransport(factory)),
            ProviderTypes.TensorFold => CreateTensorFoldTransportAdapter(factory),
            _ => new LlamaCppProviderAdapter(CreateProviderContextService(), new ProviderStatusProbe(factory),
                new OpenAiChatTransport(factory, discovery), new OpenAiEmbeddingTransport(factory), new LlamaCppRerankTransport(factory))
        };
        // Generation uses the real adapter and its wire translation; exact counting
        // is a separate, already-covered provider contract.
        var metrics = new StaticRunProviderAdapter(providerType,
            new OpenAiChatStreamParser.ProviderTurn("unused", null, [], HarnessFinishReason.Completed, null));
        return (adapter.TurnExecutor, metrics, adapter.Descriptor.DisplayName);
    }

    private static async Task<RunWorker.RunClaim> ClaimForProviderAsync(Fixture fixture, string providerType)
    {
        var claim = (await RunWorker.ClaimAsync(fixture.ConnectionString))!;
        return claim with
        {
            ProviderType = providerType,
            ProviderConfigurationJson = ThinkingTestConfiguration.WithBooleanControl(claim.ProviderConfigurationJson)
        };
    }

    private static JsonElement[] RequestMessages(JsonElement request) =>
        request.GetProperty("messages").EnumerateArray().ToArray();

    /// <summary>A later request starts with exactly what an earlier one sent, tools included: the provider can reuse its
    /// cached prefix. Returns the messages it adds.</summary>
    private static JsonElement[] AssertExtends(JsonElement earlier, JsonElement later)
    {
        var sent = RequestMessages(earlier).Select(message => message.GetRawText()).ToArray();
        var next = RequestMessages(later);
        Assert.Equal(sent, next.Take(sent.Length).Select(message => message.GetRawText()));
        Assert.Equal(earlier.GetProperty("tools").GetRawText(), later.GetProperty("tools").GetRawText());
        return next[sent.Length..];
    }

    /// <summary>One of RunWorkerPostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class RunWorkerTextualToolCallCases
    {
        [PostgreSqlTheory]
        [InlineData(ProviderTypes.LlamaCpp, false)]
        [InlineData(ProviderTypes.Vllm, false)]
        [InlineData(ProviderTypes.TensorFold, false)]
        [InlineData(ProviderTypes.TensorFold, true)]
        public async Task TextualToolCallIsCorrectedInsteadOfAnsweringAndTheNextRealCallRuns(string providerType, bool dsml)
        {
            var reply = dsml ? TextualToolCallTests.DsmlReply : TextualToolCallTests.ProductionReply;
            var fixture = await CreateFixture();
            try
            {
                var correction = TextualToolCall.Correction(TextualToolCall.Detect(reply, HarnessToolCatalog.All)!, HarnessToolCatalog.All);
                var requests = new List<JsonElement>();
                (string Status, TextualTurnRow[] Rows)? betweenTurns = null;
                using var client = new HttpClient(new StubHandler(async request =>
                {
                    using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
                    requests.Add(body.RootElement.Clone());
                    switch (requests.Count)
                    {
                        case 1:
                            return Sse(HttpStatusCode.OK, TextStream(reply,
                                promptTokens: 10, completionTokens: 7, reasoningContent: TextualReasoning));
                        case 2:
                            // The reply and correction are durable before the next model call,
                            // and the run is still active rather than completed in between.
                            betweenTurns = ((await ReadState(fixture.ConnectionString, fixture.RunId, fixture.ConversationId)).Status,
                                await ReadRunOutputRowsAsync(fixture.ConnectionString, fixture.RunId));
                            return Sse(HttpStatusCode.OK, ToolStream("real_exec", ExecTool.Name,
                                "{\"command\":\"printf real\"}", promptTokens: 20, completionTokens: 3));
                        case 3:
                            return Sse(HttpStatusCode.OK, TextStream("Inspected the files.", promptTokens: 30, completionTokens: 4));
                        default:
                            return Sse(HttpStatusCode.OK, TextStream("Continued."));
                    }
                }));
                var (executor, metrics, label) = TextualCallProvider(providerType, client);
                var workspace = Workspace(fixture);
                var runtime = new RecordingExecRuntime(workspace);
                await ExecuteClaimedRunAsync(fixture.ConnectionString, null, workspace, client,
                    await ClaimForProviderAsync(fixture, providerType),
                    providerTurnExecutor: executor, providerPromptMetrics: metrics, providerDisplayName: label,
                    execRuntime: runtime);

                Assert.Equal(3, requests.Count);
                var (statusBetween, rowsBetween) = Assert.NotNull(betweenTurns);
                Assert.Equal("running", statusBetween);
                Assert.Equal(
                    [
                        new TextualTurnRow("user", 0, "Second user\n\n" + correction),
                        new TextualTurnRow("reasoning", 1, TextualReasoning),
                        new TextualTurnRow("assistant", 2, reply)
                    ],
                    rowsBetween);

                // The next request carries the reply as plain assistant text (no fabricated
                // call) followed by the correction, which echoes no argument text.
                var second = RequestMessages(requests[1]);
                Assert.Equal(("assistant", reply),
                    (second[^2].GetProperty("role").GetString(), second[^2].GetProperty("content").GetString()));
                Assert.False(second[^2].TryGetProperty("tool_calls", out var fabricated)
                    && fabricated.ValueKind == JsonValueKind.Array);
                Assert.Equal(("user", correction),
                    (second[^1].GetProperty("role").GetString(), second[^1].GetProperty("content").GetString()));
                Assert.Contains("`exec`", correction, StringComparison.Ordinal);
                Assert.Equal(!dsml, correction.Contains("a repeated <tool_call> opener", StringComparison.Ordinal));
                Assert.Equal(!dsml, correction.Contains("exactly one <tool_call> envelope", StringComparison.Ordinal));
                Assert.Contains("executed nothing", correction, StringComparison.Ordinal);
                Assert.DoesNotContain("grep", correction, StringComparison.Ordinal);
                Assert.Equal(RequestMessages(requests[0]).Select(message => message.GetRawText()),
                    second[..^2].Select(message => message.GetRawText()));

                // Only the structured call ran; the textual one never reached the runtime.
                Assert.Equal(1, runtime.CallCount);
                var tool = Assert.Single(await ReadToolExecutions(fixture.ConnectionString, fixture.RunId));
                Assert.Equal(("real_exec", "printf real", "succeeded"), (tool.ProviderCallId, tool.Command, tool.Status));

                var state = await ReadState(fixture.ConnectionString, fixture.RunId, fixture.ConversationId);
                Assert.Equal("succeeded", state.Status);
                var rows = await ReadRunOutputRowsAsync(fixture.ConnectionString, fixture.RunId);
                Assert.Equal(rowsBetween.Append(new TextualTurnRow("assistant", 4, "Inspected the files.")), rows);
                var append = Assert.Single(await ReadInputAppendsAsync(fixture.ConnectionString, fixture.RunId));
                Assert.Equal("internal_wake", append.Origin);
                Assert.StartsWith("textual_tool_call_correction:", append.Receipt, StringComparison.Ordinal);
                Assert.Equal(("Second user".Length, ("Second user\n\n" + correction).Length), (append.Start, append.End));

                // Rebuilt from the database, the next run's prompt starts with what this run sent last: the
                // correction follows the plain-text reply, before the tool group.
                var continuedId = await QueueToolReplayContinuationAsync(fixture);
                var continuedClaim = await ClaimForProviderAsync(fixture, providerType);
                Assert.Equal(continuedId, continuedClaim.Id);
                await ExecuteClaimedRunAsync(fixture.ConnectionString, null, workspace, client, continuedClaim,
                    providerTurnExecutor: executor, providerPromptMetrics: metrics, providerDisplayName: label,
                    execRuntime: runtime);
                Assert.Equal(4, requests.Count);
                var added = AssertExtends(requests[2], requests[3]);
                Assert.Equal([("assistant", "Inspected the files."), ("user", "Continue after failed tool correction.")],
                    added.Select(message => (message.GetProperty("role").GetString(), message.GetProperty("content").GetString())));
                Assert.Equal(1, runtime.CallCount);
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }

        private sealed record Script(List<JsonElement> Requests, RecordingExecRuntime Runtime, Exception? Failure);

        /// <summary>Runs the claimed run against one reply after the other. Every request starts with the one before.</summary>
        private static async Task<Script> RunAsync(Fixture fixture, string providerType, params string[] replies)
        {
            var requests = new List<JsonElement>();
            using var client = new HttpClient(new StubHandler(async request =>
            {
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
                requests.Add(body.RootElement.Clone());
                return Sse(HttpStatusCode.OK, replies[requests.Count - 1]);
            }));
            var (executor, metrics, label) = TextualCallProvider(providerType, client);
            var workspace = Workspace(fixture);
            var runtime = new RecordingExecRuntime(workspace);
            var failure = await Record.ExceptionAsync(async () => await ExecuteClaimedRunAsync(fixture.ConnectionString, null, workspace, client,
                await ClaimForProviderAsync(fixture, providerType),
                providerTurnExecutor: executor, providerPromptMetrics: metrics, providerDisplayName: label, execRuntime: runtime));
            AssertEachStartsWithTheOneBefore([.. requests.Select(request => request.GetRawText())]);
            return new(requests, runtime, failure);
        }

        // What the last message of a request says.
        private static string Last(JsonElement request) => RequestMessages(request)[^1].GetProperty("content").GetString()!;

        private static string Exec(string id, string arguments = "{\"command\":\"printf real\"}") => ToolStream(id, ExecTool.Name, arguments);

        [PostgreSqlTheory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task CallsWrittenAsTextAreToldMorePlainlyFromTheThirdOnAndTheRunGoesOn(bool dsml)
        {
            var reply = dsml ? TextualToolCallTests.DsmlReply : TextualToolCallTests.ProductionReply;
            var fixture = await CreateFixture();
            try
            {
                var bad = TextStream(reply);
                var script = await RunAsync(fixture, ProviderTypes.TensorFold, bad, bad, bad, bad, Exec("real"), bad, TextStream("Done."));
                Assert.Null(script.Failure);
                var detection = TextualToolCall.Detect(reply, HarnessToolCatalog.All)!;
                var correction = TextualToolCall.Correction(detection, HarnessToolCatalog.All);
                var plainly = TextualToolCall.Correction(detection, HarnessToolCatalog.All, plainly: true);
                Assert.Equal([correction, correction, plainly, plainly], script.Requests[1..5].Select(Last));
                // The call that ran started the count again.
                Assert.Equal(correction, Last(script.Requests[6]));
                Assert.Equal(1, script.Runtime.CallCount);
                var state = await ReadState(fixture.ConnectionString, fixture.RunId, fixture.ConversationId);
                Assert.Equal(("succeeded", "Done."), (state.Status, state.Messages[^1]));
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }

        // A call to a tool that does not exist, one with its tags mixed up, and one that is cut off.
        [PostgreSqlFact]
        public async Task CallsWrittenAsTextThatNameNoRealToolAreCorrectedToo()
        {
            var fixture = await CreateFixture();
            try
            {
                string[] bad = [TextualToolCallTests.GarbledDsmlReply, "Let me look.\n\n<｜DSML｜ invoke name=file_read>\n</｜DSML｜ invoke>",
                    "<tool_call>\n<function=no_such_tool>\n</function>\n</tool_call>", "<tool_call>\n<function=exec>\n<parameter=command>\nls"];
                var script = await RunAsync(fixture, ProviderTypes.LlamaCpp, [.. bad.Select(reply => TextStream(reply)), Exec("real"), TextStream("Done.")]);
                Assert.Null(script.Failure);
                Assert.Equal(bad.Select((reply, index) => TextualToolCall.Correction(TextualToolCall.Detect(reply, HarnessToolCatalog.All)!,
                    HarnessToolCatalog.All, plainly: index >= BadToolCalls.PlainFrom - 1)), script.Requests[1..5].Select(Last));
                Assert.Equal(1, script.Runtime.CallCount);
                var state = await ReadState(fixture.ConnectionString, fixture.RunId, fixture.ConversationId);
                Assert.Equal(("succeeded", "Done."), (state.Status, state.Messages[^1]));
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }

        [PostgreSqlTheory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task TenRepliesWithNothingButBadCallsEndTheRun(bool textual)
        {
            var fixture = await CreateFixture();
            try
            {
                var script = await RunAsync(fixture, ProviderTypes.TensorFold, [.. Enumerable.Range(1, BadToolCalls.Limit).Select(index =>
                    textual ? TextStream(TextualToolCallTests.ProductionReply) : Exec($"call-{index}", "{\"command\":5}"))]);
                var failure = Assert.IsType<InvalidOperationException>(script.Failure);
                Assert.StartsWith("TensorFold sent only tool calls that cannot run, 10 replies in a row. ", failure.Message, StringComparison.Ordinal);
                Assert.Equal(failure.Message, RunWorker.FailureText(failure));
                Assert.Equal(BadToolCalls.Limit, script.Requests.Count);
                Assert.Equal(0, script.Runtime.CallCount);

                // Every reply is kept, and what the model was told cost the same each time from the third on.
                var rows = await ReadRunOutputRowsAsync(fixture.ConnectionString, fixture.RunId);
                Assert.Equal(textual ? BadToolCalls.Limit : 0, rows.Count(row => row.Kind == "assistant"));
                Assert.Equal(textual ? 0 : BadToolCalls.Limit, (await ReadToolExecutions(fixture.ConnectionString, fixture.RunId)).Length);
                Assert.Single(script.Requests[3..].Select(Last).Distinct());

                await RunWorker.MarkFailedAsync(fixture.ConnectionString, fixture.UserId, fixture.RunId, RunWorker.FailureText(failure),
                    TestContext.Current.CancellationToken);
                Assert.Equal(failure.Message, await ReadRunError(fixture.ConnectionString, fixture.RunId));
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }

        [PostgreSqlFact]
        public async Task ACallWithBadArgumentsIsShownACorrectOneFromTheThirdReplyOn()
        {
            var fixture = await CreateFixture();
            try
            {
                var script = await RunAsync(fixture, ProviderTypes.LlamaCpp, Exec("a", "{\"command\":5}"), Exec("b", "{\"command\":5}"), Exec("c", "{\"command\":5}"),
                    ToolStream("d", "no_such_tool", "{}"), Exec("real"), Exec("e", "{\"command\":5}"), TextStream("Done."));
                Assert.Null(script.Failure);
                const string advice = "A correct call to exec has arguments like {\\\"command\\\":\\\"<command>\\\"}";
                var told = script.Requests[1..].Select(Last).ToArray();
                Assert.Equal(told[0], told[1]);
                Assert.DoesNotContain(advice, told[0], StringComparison.Ordinal);
                Assert.Contains(advice, told[2], StringComparison.Ordinal);
                Assert.Contains("take one from your list of tools", told[3], StringComparison.Ordinal);
                Assert.Equal(told[0], told[5]);
                Assert.Equal(1, script.Runtime.CallCount);
                Assert.Equal("succeeded", (await ReadState(fixture.ConnectionString, fixture.RunId, fixture.ConversationId)).Status);
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }

        // Some servers number the calls of each reply from the start again. That used to end the run.
        [PostgreSqlTheory]
        [InlineData(ProviderTypes.LlamaCpp)]
        [InlineData(ProviderTypes.Vllm)]
        public async Task ACallWithARepeatedIdRunsUnderAnIdOfItsOwn(string providerType)
        {
            var fixture = await CreateFixture();
            try
            {
                static object Call(int index, string? id, string name, string arguments) =>
                    new { index, id, type = "function", function = new { name, arguments } };
                var script = await RunAsync(fixture, providerType,
                    ToolCallsStream([Call(0, "call_0", ExecTool.Name, "{\"command\":\"printf one\"}"), Call(1, "call_0", ExecTool.Name, "{\"command\":\"printf two\"}")]),
                    ToolCallsStream([Call(0, "call_0", ExecTool.Name, "{\"command\":\"printf three\"}"), Call(1, null, "", "{}")]),
                    TextStream("Done."));
                Assert.Null(script.Failure);
                Assert.Equal(3, script.Runtime.CallCount);
                var tools = await ReadToolExecutions(fixture.ConnectionString, fixture.RunId);
                Assert.Equal(["printf one", "printf two", "printf three"], tools.Where(tool => tool.Status == "succeeded").Select(tool => tool.Command));
                Assert.Equal(4, tools.Select(tool => tool.ProviderCallId).Distinct().Count());
                Assert.Equal("call_0", tools[0].ProviderCallId);
                Assert.Contains("without a usable tool name", tools[3].Error, StringComparison.Ordinal);

                // Every result answers the call before it.
                var messages = RequestMessages(script.Requests[2]);
                Assert.Equal(messages.Where(message => message.TryGetProperty("tool_calls", out var calls) && calls.ValueKind == JsonValueKind.Array)
                        .SelectMany(message => message.GetProperty("tool_calls").EnumerateArray()).Select(call => call.GetProperty("id").GetString()),
                    messages.Where(message => message.GetProperty("role").GetString() == "tool").Select(message => message.GetProperty("tool_call_id").GetString()));
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }

        [PostgreSqlFact]
        public async Task CallsCutAtTheOutputLimitDoNotEndTheRun()
        {
            var fixture = await CreateFixture();
            try
            {
                string Cut(string id) => LengthStream(null, id, FileTools.CreateName, "{\"path\":\"a.txt\",\"content\":\"abc");
                var script = await RunAsync(fixture, ProviderTypes.LlamaCpp, Cut("a"), Cut("b"), Cut("c"), Cut("d"), Exec("real"), TextStream("Done."));
                Assert.Null(script.Failure);
                Assert.Equal(1, script.Runtime.CallCount);
                Assert.DoesNotContain("Write much less", Last(script.Requests[2]), StringComparison.Ordinal);
                Assert.Contains("Write much less in one call", Last(script.Requests[3]), StringComparison.Ordinal);
                Assert.Equal(Last(script.Requests[3]), Last(script.Requests[4]));
                Assert.Equal("succeeded", (await ReadState(fixture.ConnectionString, fixture.RunId, fixture.ConversationId)).Status);
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }

        [PostgreSqlFact]
        public async Task ACallWrittenAsTextAndCutAtTheOutputLimitIsToldToWriteLess()
        {
            var fixture = await CreateFixture();
            try
            {
                var script = await RunAsync(fixture, ProviderTypes.LlamaCpp,
                    LengthStream("<｜DSML｜ calls>\n<｜DSML｜ invoke name=\"file_create\">\n<｜DSML｜ parameter name=\"content\" string=\"true\">abc"),
                    Exec("real"), TextStream("Done."));
                Assert.Null(script.Failure);
                Assert.Contains("written as plain text with broken markup.", Last(script.Requests[1]), StringComparison.Ordinal);
                Assert.Contains("The reply was cut off at the output token limit. Write much less in one call: ", Last(script.Requests[1]), StringComparison.Ordinal);
                Assert.Equal(1, script.Runtime.CallCount);
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }

        [PostgreSqlFact]
        public async Task CorrectionWithoutRoomInTheRunInputKeepsTheReplyAndFailsExplicitly()
        {
            var fixture = await CreateFixture();
            try
            {
                // Earlier boundary appends can leave the run input near its size limit
                // after the transcript was admitted; simulate that during the turn.
                var full = new string('x', ConversationWakeStore.MaximumMessageBytes - 100);
                using var client = new HttpClient(new StubHandler(async _ =>
                {
                    await using var connection = new NpgsqlConnection(fixture.ConnectionString);
                    await connection.OpenAsync(TestContext.Current.CancellationToken);
                    await using var grow = new NpgsqlCommand(
                        "UPDATE messages SET content=@content WHERE run_id=@run AND run_sequence=0", connection);
                    grow.Parameters.AddWithValue("content", full);
                    grow.Parameters.AddWithValue("run", fixture.RunId);
                    Assert.Equal(1, await grow.ExecuteNonQueryAsync(TestContext.Current.CancellationToken));
                    return Sse(HttpStatusCode.OK, TextStream(TextualToolCallTests.ProductionReply));
                }));
                var (executor, metrics, label) = TextualCallProvider(ProviderTypes.LlamaCpp, client);
                var workspace = Workspace(fixture);
                var runtime = new RecordingExecRuntime(workspace);
                var claim = await ClaimForProviderAsync(fixture, ProviderTypes.LlamaCpp);
                var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => ExecuteClaimedRunAsync(
                    fixture.ConnectionString, null, workspace, client, claim,
                    providerTurnExecutor: executor, providerPromptMetrics: metrics, providerDisplayName: label,
                    execRuntime: runtime));

                Assert.Contains("could not record its correction", failure.Message, StringComparison.Ordinal);
                Assert.Equal(0, runtime.CallCount);
                Assert.Equal(
                    [new TextualTurnRow("user", 0, full), new TextualTurnRow("assistant", 1, TextualToolCallTests.ProductionReply)],
                    await ReadRunOutputRowsAsync(fixture.ConnectionString, fixture.RunId));
                Assert.Empty(await ReadInputAppendsAsync(fixture.ConnectionString, fixture.RunId));
                Assert.Equal("running", (await ReadState(fixture.ConnectionString, fixture.RunId, fixture.ConversationId)).Status);
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }

        [PostgreSqlFact]
        public async Task AnExampleOfToolCallMarkupRemainsTheAnswer()
        {
            string[] answers =
            [
                "The provider expects:\n<tool_call>\n<function=exec>\n<parameter=command>\nls\n</parameter>\n</function>\n</tool_call>\nIt then runs the command.",
                "```xml\n<tool_call>\n<function=exec>\n</function>\n</tool_call>\n```",
                "A call looks so:\n```\n<｜DSML｜ calls>\n<｜DSML｜ invoke name=\"exec\">\n</｜DSML｜ invoke>\n</｜DSML｜ calls>\n```",
                "<｜DSML｜tool_calls>\n<｜DSML｜invoke name=\"exec\">\n</｜DSML｜invoke>\n</｜DSML｜tool_calls>\nThat is how a call looks."
            ];
            foreach (var answer in answers)
            {
                var fixture = await CreateFixture();
                try
                {
                    var providerCalls = 0;
                    using var client = new HttpClient(new StubHandler(_ =>
                    {
                        Assert.Equal(1, ++providerCalls);
                        return Task.FromResult(Sse(HttpStatusCode.OK, TextStream(answer)));
                    }));
                    var (executor, metrics, label) = TextualCallProvider(ProviderTypes.LlamaCpp, client);
                    await ExecuteClaimedRunAsync(fixture.ConnectionString, null, Workspace(fixture), client,
                        await ClaimForProviderAsync(fixture, ProviderTypes.LlamaCpp),
                        providerTurnExecutor: executor, providerPromptMetrics: metrics, providerDisplayName: label);
                    var state = await ReadState(fixture.ConnectionString, fixture.RunId, fixture.ConversationId);
                    Assert.Equal(("succeeded", answer), (state.Status, state.Messages[^1]));
                    Assert.Empty(await ReadInputAppendsAsync(fixture.ConnectionString, fixture.RunId));
                }
                finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
            }
        }
    }
}
