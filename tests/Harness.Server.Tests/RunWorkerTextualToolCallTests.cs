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
                new OpenAiChatTransport(factory, discovery), new OpenAiEmbeddingTransport(factory)),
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
                var correction = TextualToolCall.Correction(TextualToolCall.Detect(reply, HarnessToolCatalog.All)!);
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

                // Replay from durable history: the correction rides with the run's input
                // (Harness-attributed), the reply stays plain text, and the tool group,
                // result and answer are unchanged from the live requests.
                var continuedId = await QueueToolReplayContinuationAsync(fixture);
                var continuedClaim = await ClaimForProviderAsync(fixture, providerType);
                Assert.Equal(continuedId, continuedClaim.Id);
                await ExecuteClaimedRunAsync(fixture.ConnectionString, null, workspace, client, continuedClaim,
                    providerTurnExecutor: executor, providerPromptMetrics: metrics, providerDisplayName: label,
                    execRuntime: runtime);
                Assert.Equal(4, requests.Count);
                var replay = RequestMessages(requests[3]);
                var start = Array.FindIndex(replay, message => message.GetProperty("role").GetString() == "user"
                    && message.GetProperty("content").GetString() == "Second user\n\n" + correction);
                Assert.True(start > 0);
                var third = RequestMessages(requests[2]);
                Assert.Equal(("assistant", reply),
                    (replay[start + 1].GetProperty("role").GetString(), replay[start + 1].GetProperty("content").GetString()));
                Assert.False(replay[start + 1].TryGetProperty("tool_calls", out var replayed)
                    && replayed.ValueKind == JsonValueKind.Array);
                Assert.Equal(ReplayGroup(requests[2], "real_exec").GetRawText(), replay[start + 2].GetRawText());
                Assert.Equal(third[^1].GetRawText(), replay[start + 3].GetRawText());
                Assert.Equal(("assistant", "Inspected the files."),
                    (replay[start + 4].GetProperty("role").GetString(), replay[start + 4].GetProperty("content").GetString()));
                Assert.Equal(("user", "Continue after failed tool correction."),
                    (replay[^1].GetProperty("role").GetString(), replay[^1].GetProperty("content").GetString()));
                Assert.Equal(start + 6, replay.Length);
                Assert.Equal(1, runtime.CallCount);
            }
            finally { await PostgresTestSupport.DeleteUsers(fixture.ConnectionString, fixture.UserId); }
        }

        [PostgreSqlTheory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task RepeatedTextualToolCallsFailTheRunAfterTwoCorrections(bool dsml)
        {
            var reply = dsml ? TextualToolCallTests.DsmlReply : TextualToolCallTests.ProductionReply;
            var fixture = await CreateFixture();
            try
            {
                var requests = new List<JsonElement>();
                using var client = new HttpClient(new StubHandler(async request =>
                {
                    using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
                    requests.Add(body.RootElement.Clone());
                    return Sse(HttpStatusCode.OK, TextStream(reply));
                }));
                var (executor, metrics, label) = TextualCallProvider(ProviderTypes.TensorFold, client);
                var workspace = Workspace(fixture);
                var runtime = new RecordingExecRuntime(workspace);
                var claim = await ClaimForProviderAsync(fixture, ProviderTypes.TensorFold);
                var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => ExecuteClaimedRunAsync(
                    fixture.ConnectionString, null, workspace, client, claim,
                    providerTurnExecutor: executor, providerPromptMetrics: metrics, providerDisplayName: label,
                    execRuntime: runtime));

                var detection = TextualToolCall.Detect(reply, HarnessToolCatalog.All)!;
                Assert.Equal(TextualToolCall.ExhaustedMessage("TensorFold", detection), failure.Message);
                Assert.Equal(failure.Message, RunWorker.FailureText(failure));
                Assert.Equal(TextualToolCall.MaxCorrectionsPerRun + 1, requests.Count);
                Assert.Equal(0, runtime.CallCount);
                Assert.Empty(await ReadToolExecutions(fixture.ConnectionString, fixture.RunId));
                Assert.NotEqual("succeeded", (await ReadState(fixture.ConnectionString, fixture.RunId, fixture.ConversationId)).Status);

                // Every reply is kept as nonterminal output; exactly two corrections were given.
                var correction = TextualToolCall.Correction(detection);
                Assert.Equal(
                    [
                        new TextualTurnRow("user", 0, "Second user\n\n" + correction + "\n\n" + correction),
                        new TextualTurnRow("assistant", 1, reply),
                        new TextualTurnRow("assistant", 2, reply),
                        new TextualTurnRow("assistant", 3, reply)
                    ],
                    await ReadRunOutputRowsAsync(fixture.ConnectionString, fixture.RunId));
                Assert.Equal(2, (await ReadInputAppendsAsync(fixture.ConnectionString, fixture.RunId)).Length);
                var last = RequestMessages(requests[2]);
                Assert.Equal(new[] { "assistant", "user", "assistant", "user" },
                    last[^4..].Select(message => message.GetProperty("role").GetString()));

                await RunWorker.MarkFailedAsync(fixture.ConnectionString, fixture.UserId, fixture.RunId, RunWorker.FailureText(failure),
                    TestContext.Current.CancellationToken);
                Assert.Equal("failed", (await ReadState(fixture.ConnectionString, fixture.RunId, fixture.ConversationId)).Status);
                Assert.Equal(failure.Message, await ReadRunError(fixture.ConnectionString, fixture.RunId));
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
        public async Task ToolCallMarkupThatIsNotAnAdvertisedCallRemainsTheAnswer()
        {
            string[] answers =
            [
                "<tool_call>\n<function=delete_everything>\n<parameter=path>\n/\n</parameter>\n</function>\n</tool_call>",
                "The provider expects:\n<tool_call>\n<function=exec>\n<parameter=command>\nls\n</parameter>\n</function>\n</tool_call>",
                "```xml\n<tool_call>\n<function=exec>\n</function>\n</tool_call>\n```",
                "<｜DSML｜ calls>\n<｜DSML｜ invoke name=\"delete_everything\">\n</｜DSML｜ invoke>\n</｜DSML｜ calls>",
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
