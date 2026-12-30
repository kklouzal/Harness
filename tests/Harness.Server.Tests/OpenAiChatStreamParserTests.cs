using System.Text;
using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

public sealed class OpenAiChatStreamParserTests
{
    [Fact]
    public async Task AcceptsNullUsageOnChoiceChunksBeforeFinalUsageTotals()
    {
        var stream =
            "data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"Answer\"},\"finish_reason\":null}],\"usage\":null}\n\n"
            + "data: {\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":\"stop\"}],\"usage\":null}\n\n"
            + "data: {\"choices\":[],\"usage\":{\"prompt_tokens\":7,\"completion_tokens\":3,\"total_tokens\":10}}\n\n"
            + Done;

        var turn = await OpenAiChatStreamParser.ParseAsync(
            new OneByteStream(Encoding.UTF8.GetBytes(stream)));

        Assert.Equal("Answer", turn.Content);
        Assert.Equal(new OpenAiChatStreamParser.ProviderUsage(7, 3, 10), turn.Usage);
    }

    // vLLM 1.5.2's tool parser (captured from a live DeepSeek V4.1 Flash server) sends "tool_calls": [] in a
    // content delta and repeats id, type and name as JSON null in the arguments delta. Both mean nothing in
    // that delta; the call assembles as if the fields were absent.
    [Fact]
    public async Task AcceptsVllmEmptyToolCallsAndNullContinuationFields()
    {
        var stream =
            Chunk("{\"role\":\"assistant\",\"content\":\"\"}")
            + Chunk("{\"reasoning\":\"Need call get_time.\"}")
            + Chunk("{\"content\":\"\\n\\n\",\"tool_calls\":[]}")
            + Chunk("{\"content\":null,\"tool_calls\":[{\"id\":\"call_347cbb26c9f045eb87e83f43\",\"type\":\"function\",\"index\":0,\"function\":{\"name\":\"get_time\",\"arguments\":\"\"}}]}")
            + Chunk("{\"content\":null,\"tool_calls\":[{\"id\":null,\"type\":null,\"index\":0,\"function\":{\"name\":null,\"arguments\":\"{}\"}}]}")
            + Chunk("{\"content\":\"\",\"tool_calls\":null}", "tool_calls")
            + Done;

        var turn = await OpenAiChatStreamParser.ParseAsync(new OneByteStream(Encoding.UTF8.GetBytes(stream)));

        var call = Assert.Single(turn.ToolCalls);
        Assert.Equal("call_347cbb26c9f045eb87e83f43", call.Id);
        Assert.Equal("get_time", call.Name);
        Assert.Equal("{}", call.ArgumentsJson);
    }

    // Captured from the owner's remote provider (vLLM 1.5.2 behind a LiteLLM gateway): the final usage chunk carries one
    // empty choice instead of vLLM's empty choices list.
    [Fact]
    public async Task AcceptsAGatewayUsageChunkWithOneEmptyChoiceAfterTheFinish()
    {
        const string usage = "{\"completion_tokens\":33,\"prompt_tokens\":280,\"total_tokens\":313,\"completion_tokens_details\":{\"reasoning_tokens\":11,\"text_tokens\":22},\"prompt_tokens_details\":{\"cached_tokens\":256}}";
        var stream =
            Chunk("{\"role\":\"assistant\",\"content\":\"\"}")
            + Chunk("{\"reasoning_content\":\"Need use clock tool.\"}")
            + Chunk("{\"tool_calls\":[{\"id\":\"call_d319c2f26711468fbd782b94\",\"function\":{\"arguments\":\"\",\"name\":\"clock\"},\"type\":\"function\",\"index\":0}]}")
            + Chunk("{\"tool_calls\":[{\"function\":{\"arguments\":\"{}\"},\"type\":\"function\",\"index\":0}]}")
            + Chunk("{}", "tool_calls")
            + "data: {\"id\":\"chatcmpl-871bc335be238b7c\",\"object\":\"chat.completion.chunk\",\"model\":\"deepseek-v4.1-flash\",\"system_fingerprint\":\"vllm-1.5.2\",\"choices\":[{\"index\":0,\"delta\":{}}],\"usage\":" + usage + "}\n\n"
            + Done;

        var turn = await OpenAiChatStreamParser.ParseAsync(new OneByteStream(Encoding.UTF8.GetBytes(stream)));

        var call = Assert.Single(turn.ToolCalls);
        Assert.Equal("clock", call.Name);
        Assert.Equal("{}", call.ArgumentsJson);
        Assert.Equal(new OpenAiChatStreamParser.ProviderUsage(280, 33, 313, 256), turn.Usage);
    }

    // Output after the finish, or a second usage chunk, still breaks the contract.
    [Fact]
    public async Task AChoiceCarryingOutputAfterTheFinishStillFails()
    {
        const string usage = "{\"completion_tokens\":1,\"prompt_tokens\":1,\"total_tokens\":2}";
        string Trailer(string choice) => "data: {\"choices\":[" + choice + "],\"usage\":" + usage + "}\n\n";
        const string afterFinish = "llama.cpp returned a choice chunk after its finish reason.";
        foreach (var (trailer, message) in new[]
                 {
                     (Trailer("{\"index\":0,\"delta\":{\"content\":\"late\"}}"), afterFinish),
                     (Trailer("{\"index\":0,\"delta\":{},\"finish_reason\":\"stop\"}"), afterFinish),
                     (Trailer("{\"index\":1,\"delta\":{}}"), afterFinish),
                     (Trailer("{\"index\":0,\"delta\":{}}") + Trailer("{\"index\":0,\"delta\":{}}"),
                         "llama.cpp returned an invalid streaming choices shape or usage-only chunk.")
                 })
        {
            var stream = Chunk("{\"content\":\"hi\"}", "stop") + trailer + Done;
            var exception = await Assert.ThrowsAsync<OpenAiChatStreamParser.ProviderStreamProtocolException>(() =>
                OpenAiChatStreamParser.ParseAsync(new OneByteStream(Encoding.UTF8.GetBytes(stream))));
            Assert.Equal(message, exception.Message);
        }
    }

    // A null never replaces a value already received, and a real change still breaks the contract.
    [Fact]
    public async Task ANullContinuationFieldIsAbsentButAChangedNameStillFails()
    {
        var changed =
            Chunk("{\"tool_calls\":[{\"id\":\"call_1\",\"type\":\"function\",\"index\":0,\"function\":{\"name\":\"get_time\",\"arguments\":\"\"}}]}")
            + Chunk("{\"tool_calls\":[{\"index\":0,\"function\":{\"name\":\"other\",\"arguments\":\"{}\"}}]}", "tool_calls")
            + Done;
        await Assert.ThrowsAnyAsync<Exception>(() => OpenAiChatStreamParser.ParseAsync(new OneByteStream(Encoding.UTF8.GetBytes(changed))));

        var notAnArray = Chunk("{\"tool_calls\":{}}", "stop") + Done;
        await Assert.ThrowsAnyAsync<Exception>(() => OpenAiChatStreamParser.ParseAsync(new OneByteStream(Encoding.UTF8.GetBytes(notAnArray))));
    }

    [Fact]
    public async Task AssemblesTextAndPublishesExactDeltasAcrossUtf8ReadBoundaries()
    {
        var bytes = Encoding.UTF8.GetBytes(
            Chunk("{\"role\":\"assistant\",\"content\":\"A€\"}")
            + Chunk("{\"content\":\"😀Z\"}", "stop") + Done);
        var deltas = new List<string>();
        var turn = await OpenAiChatStreamParser.ParseAsync(
            new OneByteStream(bytes),
            (delta, _) => { deltas.Add(delta); return ValueTask.CompletedTask; });

        Assert.Equal("A€😀Z", turn.Content);
        Assert.Equal(["A€", "😀Z"], deltas);
        Assert.Empty(turn.ToolCalls);
    }

    [Fact]
    public async Task KeepsReasoningSeparateAndPublishesItsExactDeltas()
    {
        var reasoningDeltas = new List<string>();
        var answerDeltas = new List<string>();
        var stream = Chunk("{\"reasoning_content\":\"inspect \"}")
            + Chunk("{\"reasoning_content\":\"state\",\"content\":\"Answer\"}", "stop") + Done;

        var turn = await OpenAiChatStreamParser.ParseAsync(
            new MemoryStream(Encoding.UTF8.GetBytes(stream)),
            (delta, _) => { answerDeltas.Add(delta); return ValueTask.CompletedTask; },
            (delta, _) => { reasoningDeltas.Add(delta); return ValueTask.CompletedTask; });

        Assert.Equal("inspect state", turn.ReasoningContent);
        Assert.Equal("Answer", turn.Content);
        Assert.Equal(["inspect ", "state"], reasoningDeltas);
        Assert.Equal(["Answer"], answerDeltas);
    }

    [Fact]
    public async Task AcceptsVllmReasoningAliasAndPublishesExactAccumulatedDeltas()
    {
        var reasoningDeltas = new List<string>();
        var answerDeltas = new List<string>();
        var stream =
            "data: {\"id\":\"chatcmpl-vllm\",\"object\":\"chat.completion.chunk\",\"choices\":[{\"index\":0,\"delta\":{\"role\":\"assistant\",\"reasoning\":\"inspect € \"},\"finish_reason\":null}]}\n\n"
            + "data: {\"id\":\"chatcmpl-vllm\",\"object\":\"chat.completion.chunk\",\"choices\":[{\"index\":0,\"delta\":{\"reasoning\":\"state\",\"content\":\"Answer\"},\"finish_reason\":\"stop\"}]}\n\n"
            + "data: {\"id\":\"chatcmpl-vllm\",\"object\":\"chat.completion.chunk\",\"choices\":[],\"usage\":{\"prompt_tokens\":7,\"completion_tokens\":3,\"total_tokens\":10}}\n\n"
            + Done;

        var turn = await OpenAiChatStreamParser.ParseAsync(
            new OneByteStream(Encoding.UTF8.GetBytes(stream)),
            (delta, _) => { answerDeltas.Add(delta); return ValueTask.CompletedTask; },
            (delta, _) => { reasoningDeltas.Add(delta); return ValueTask.CompletedTask; },
            providerLabel: "vLLM");

        Assert.Equal("inspect € state", turn.ReasoningContent);
        Assert.Equal("Answer", turn.Content);
        Assert.Equal(["inspect € ", "state"], reasoningDeltas);
        Assert.Equal(["Answer"], answerDeltas);
        Assert.Equal(new OpenAiChatStreamParser.ProviderUsage(7, 3, 10), turn.Usage);
    }

    [Fact]
    public async Task RejectsAmbiguousVllmReasoningAliasesWithoutDoubleCounting()
    {
        var reasoningDeltas = new List<string>();
        var stream = Chunk("{\"reasoning\":\"accepted first\"}")
            + Chunk("{\"reasoning_content\":\"legacy\",\"reasoning\":\"vllm\"}", "stop") + Done;

        var exception = await Assert.ThrowsAsync<OpenAiChatStreamParser.ProviderStreamProtocolException>(() =>
            OpenAiChatStreamParser.ParseAsync(
                new MemoryStream(Encoding.UTF8.GetBytes(stream)),
                onReasoningDelta: (delta, _) => { reasoningDeltas.Add(delta); return ValueTask.CompletedTask; },
                providerLabel: "vLLM"));

        Assert.Contains("vLLM returned ambiguous streaming reasoning aliases", exception.Message, StringComparison.Ordinal);
        Assert.Equal("accepted first", exception.PartialTurn.ReasoningContent);
        Assert.Equal(["accepted first"], reasoningDeltas);
    }

    [Fact]
    public async Task RejectsInvalidVllmReasoningAliasShape()
    {
        var exception = await Assert.ThrowsAsync<OpenAiChatStreamParser.ProviderStreamProtocolException>(() =>
            OpenAiChatStreamParser.ParseAsync(
                new MemoryStream(Encoding.UTF8.GetBytes(Chunk("{\"reasoning\":{}}", "stop") + Done)),
                providerLabel: "vLLM"));

        Assert.Contains("vLLM returned invalid streaming reasoning content", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RejectsInvalidAndOversizedReasoningContent()
    {
        await Reject(Chunk("{\"reasoning_content\":{}}", "stop") + Done, "reasoning content");
        var reasoningChunk = new string('x', 200_000);
        var reasoningStream = string.Concat(
            Enumerable.Repeat(
                Chunk("{\"reasoning_content\":" + JsonSerializer.Serialize(reasoningChunk) + "}"),
                RunWorker.MaxReasoningContentBytes / reasoningChunk.Length));
        await Reject(
            reasoningStream + Chunk("{\"reasoning_content\":" + JsonSerializer.Serialize(
                new string('x', RunWorker.MaxReasoningContentBytes % reasoningChunk.Length)) + "}")
            + Chunk("{\"reasoning_content\":\"x\"}", "stop") + Done,
            "reasoning content exceeded",
            2_621_440);
    }

    [Fact]
    public async Task AssemblesFragmentedAndMultipleToolCallsByOrderedIndex()
    {
        var stream =
            Chunk("{\"role\":\"assistant\",\"tool_calls\":[{\"index\":0,\"id\":\"c1\",\"type\":\"function\",\"function\":{\"name\":\"exec\",\"arguments\":\"{\\\"command\\\":\"}}]}")
            + Chunk("{\"tool_calls\":[{\"index\":0,\"function\":{\"arguments\":\"\\\"one\\\"}\"}},{\"index\":1,\"id\":\"c2\",\"type\":\"function\",\"function\":{\"name\":\"exec\",\"arguments\":\"{\\\"command\\\":\\\"two\\\"}\"}}]}", "tool_calls")
            + Done;
        var turn = await Parse(stream);

        Assert.Null(turn.Content);
        Assert.Collection(turn.ToolCalls,
            first => { Assert.Equal("c1", first.Id); Assert.Equal("{\"command\":\"one\"}", first.ArgumentsJson); },
            second => { Assert.Equal("c2", second.Id); Assert.Equal("{\"command\":\"two\"}", second.ArgumentsJson); });
    }

    [Fact]
    public async Task PublishesToolCallStartBeforeArgumentsAndStreamFinish()
    {
        var prefix = Encoding.UTF8.GetBytes(Chunk(
            "{\"role\":\"assistant\",\"tool_calls\":[{\"index\":0,\"id\":\"call-live\",\"type\":\"function\",\"function\":{\"name\":\"exec\",\"arguments\":\"{\\\"command\\\":\"}}]}"));
        var started = new TaskCompletionSource<OpenAiChatStreamParser.ProviderToolCallStart>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var parsing = OpenAiChatStreamParser.ParseAsync(
            new PrefixThenBlockingStream(prefix),
            cancellationToken: cancellation.Token,
            onToolCallStarted: (call, _) =>
            {
                started.TrySetResult(call);
                return ValueTask.CompletedTask;
            });

        var notification = await started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(new("call-live", "exec"), notification);
        Assert.False(parsing.IsCompleted);

        await cancellation.CancelAsync();
        await Assert.ThrowsAsync<OpenAiChatStreamParser.ProviderStreamCanceledException>(
            async () => await parsing);
    }

    [Fact]
    public async Task PublishesEachToolCallStartOnlyOnceAcrossArgumentFragments()
    {
        var starts = new List<OpenAiChatStreamParser.ProviderToolCallStart>();
        var stream =
            Chunk("{\"tool_calls\":[{\"index\":0,\"id\":\"c1\",\"type\":\"function\",\"function\":{\"name\":\"exec\",\"arguments\":\"{\"}}]}")
            + Chunk("{\"tool_calls\":[{\"index\":0,\"function\":{\"arguments\":\"}\"}}]}", "tool_calls")
            + Done;

        await OpenAiChatStreamParser.ParseAsync(
            new MemoryStream(Encoding.UTF8.GetBytes(stream)),
            onToolCallStarted: (call, _) =>
            {
                starts.Add(call);
                return ValueTask.CompletedTask;
            });

        Assert.Equal([new("c1", "exec")], starts);
    }

    [Theory]
    [InlineData("data: nope\n\ndata: [DONE]\n\n", "invalid JSON")]
    [InlineData("data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"answer\"},\"finish_reason\":\"stop\"}],\"usage\":{\"prompt_tokens\":1,\"completion_tokens\":1,\"total_tokens\":2}}\n\ndata: [DONE]\n\n", "usage on a choice")]
    [InlineData("data: {\"choices\":[]}\n\ndata: [DONE]\n\n", "choices shape")]
    [InlineData("data: {\"choices\":[{\"index\":1,\"delta\":{},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n", "choice index")]
    [InlineData("data: {\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":\"stop\"}]}\n\n", "without [DONE]")]
    [InlineData("data: {\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":null}]}\n\ndata: [DONE]\n\n", "without a finish reason")]
    public async Task RejectsMalformedOrUnterminatedStreams(string stream, string expected)
    {
        var exception = await Assert.ThrowsAnyAsync<InvalidOperationException>(() => Parse(stream));
        Assert.Contains(expected, exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RejectsCompletedToolCallWithoutFunctionType()
    {
        await Reject(
            Chunk("{\"tool_calls\":[{\"index\":0,\"id\":\"a\",\"function\":{\"name\":\"exec\",\"arguments\":\"{}\"}}]}", "tool_calls") + Done,
            "incomplete function tool call");
    }

    [Fact]
    public async Task AcceptsAssistantContentWithNativeToolCall()
    {
        var turn = await Parse(
            Chunk("{\"content\":\"I will inspect it.\",\"tool_calls\":[{\"index\":0,\"id\":\"call-a\",\"type\":\"function\",\"function\":{\"name\":\"exec\",\"arguments\":\"{\\\"command\\\":\\\"pwd\\\"}\"}}]}", "tool_calls") + Done);

        Assert.Equal("I will inspect it.", turn.Content);
        var call = Assert.Single(turn.ToolCalls);
        Assert.Equal("call-a", call.Id);
        Assert.Equal("{\"command\":\"pwd\"}", call.ArgumentsJson);
    }

    [Fact]
    public async Task AcceptsFinishAndDoneInOneReadWithoutTrailingBytes()
    {
        var turn = await Parse(Chunk("{\"content\":\"complete\"}", "stop") + Done);
        Assert.Equal("complete", turn.Content);
    }

    [Fact]
    public async Task AcceptsTerminalUsageOnlyChunk()
    {
        var turn = await Parse(Chunk("{\"content\":\"complete\"}", "stop")
            + "data: {\"choices\":[],\"usage\":{\"prompt_tokens\":12,\"completion_tokens\":3,\"total_tokens\":15}}\n\n" + Done);
        Assert.Equal(new OpenAiChatStreamParser.ProviderUsage(12, 3, 15), turn.Usage);
    }

    [Fact]
    public async Task AcceptsAdditionalTerminalUsageMetadata()
    {
        var turn = await Parse(Chunk("{\"content\":\"complete\"}", "stop")
            + "data: {\"choices\":[],\"usage\":{\"prompt_tokens\":12,\"completion_tokens\":3,\"total_tokens\":15,\"prompt_tokens_details\":{\"cached_tokens\":7,\"cache_write_tokens\":2}}}\n\n" + Done);

        Assert.Equal(new OpenAiChatStreamParser.ProviderUsage(12, 3, 15, 7, 2), turn.Usage);
    }

    [Fact]
    public async Task TranslatesVllmCreatedCacheTokensToNeutralCacheWriteUsage()
    {
        var stream = Chunk("{\"content\":\"complete\"}", "stop")
            + "data: {\"choices\":[],\"usage\":{\"prompt_tokens\":12,\"completion_tokens\":3,\"total_tokens\":15,\"prompt_tokens_details\":{\"cached_tokens\":7,\"created_cache_tokens\":5}}}\n\n"
            + Done;

        var turn = await OpenAiChatStreamParser.ParseAsync(
            new MemoryStream(Encoding.UTF8.GetBytes(stream)),
            telemetryDialect: OpenAiChatTelemetryDialect.Vllm,
            providerLabel: "vLLM");

        Assert.Equal(new OpenAiChatStreamParser.ProviderUsage(12, 3, 15, 7, 5), turn.Usage);
    }

    [Theory]
    [InlineData("{\"cached_tokens\":7,\"created_cache_tokens\":null}", 7, null)]
    [InlineData("{\"cached_tokens\":null,\"created_cache_tokens\":5}", null, 5)]
    [InlineData("{\"multimodal_tokens\":{\"image\":4}}", null, null)]
    public async Task VllmPromptCacheDetailsRemainIndependentlyOptional(
        string details,
        int? expectedCached,
        int? expectedCreated)
    {
        var stream = Chunk("{\"content\":\"complete\"}", "stop")
            + "data: {\"choices\":[],\"usage\":{\"prompt_tokens\":12,\"completion_tokens\":3,\"total_tokens\":15,\"prompt_tokens_details\":"
            + details + "}}\n\n" + Done;

        var turn = await OpenAiChatStreamParser.ParseAsync(
            new MemoryStream(Encoding.UTF8.GetBytes(stream)),
            telemetryDialect: OpenAiChatTelemetryDialect.Vllm,
            providerLabel: "vLLM");

        Assert.Equal(
            new OpenAiChatStreamParser.ProviderUsage(
                12, 3, 15, expectedCached, expectedCreated),
            turn.Usage);
    }

    [Fact]
    public async Task LlamaCppDialectPublishesPromptProgressAndTranslatesFinalTimings()
    {
        var progress = new List<HarnessProviderProgress>();
        var stream =
            "data: {\"choices\":[{\"index\":0,\"delta\":{\"role\":\"assistant\"},\"finish_reason\":null}],\"prompt_progress\":{\"total\":12,\"cache\":4,\"processed\":4,\"time_ms\":0}}\n\n"
            + "data: {\"choices\":[{\"index\":0,\"delta\":{\"role\":\"assistant\"},\"finish_reason\":null}],\"prompt_progress\":{\"total\":12,\"cache\":4,\"processed\":12,\"time_ms\":80.5}}\n\n"
            + Chunk("{\"role\":\"assistant\",\"content\":\"complete\"}", "stop")
            + "data: {\"choices\":[],\"usage\":{\"prompt_tokens\":12,\"completion_tokens\":3,\"total_tokens\":15},\"timings\":{\"cache_n\":4,\"prompt_n\":8,\"prompt_ms\":80.5,\"prompt_per_second\":99.4,\"predicted_n\":3,\"predicted_ms\":30.25,\"predicted_per_second\":99.2}}\n\n"
            + Done;

        var turn = await OpenAiChatStreamParser.ParseAsync(
            new MemoryStream(Encoding.UTF8.GetBytes(stream)),
            onProviderProgress: (item, _) =>
            {
                progress.Add(item);
                return ValueTask.CompletedTask;
            },
            telemetryDialect: OpenAiChatTelemetryDialect.LlamaCpp);

        Assert.Equal([4L, 12L], progress.Select(item => item.ProcessedInputTokens));
        Assert.Equal(80.5, progress[1].ElapsedMilliseconds);
        Assert.Equal(new HarnessProviderMetrics(
            InputTokens: 12,
            CachedInputTokens: 4,
            OutputTokens: 3,
            InputProcessingMilliseconds: 80.5,
            GenerationMilliseconds: 30.25,
            InputTokensPerSecond: 99.4,
            OutputTokensPerSecond: 99.2), turn.ProviderMetrics);
    }

    [Fact]
    public async Task VllmDialectTranslatesFinalPerRequestMetrics()
    {
        var stream = Chunk("{\"content\":\"complete\"}", "stop")
            + "data: {\"choices\":[],\"usage\":{\"prompt_tokens\":12,\"completion_tokens\":3,\"total_tokens\":15},\"metrics\":{\"time_to_first_token_ms\":85.2,\"generation_time_ms\":1240.5,\"queue_time_ms\":12.3,\"mean_itl_ms\":9.1,\"tokens_per_second\":103.2}}\n\n"
            + Done;

        var turn = await OpenAiChatStreamParser.ParseAsync(
            new MemoryStream(Encoding.UTF8.GetBytes(stream)),
            telemetryDialect: OpenAiChatTelemetryDialect.Vllm,
            providerLabel: "vLLM");

        Assert.Equal(new HarnessProviderMetrics(
            TimeToFirstTokenMilliseconds: 85.2,
            QueueTimeMilliseconds: 12.3,
            GenerationMilliseconds: 1240.5,
            MeanInterTokenLatencyMilliseconds: 9.1,
            OverallOutputTokensPerSecond: 103.2), turn.ProviderMetrics);
    }

    [Fact]
    public async Task RejectsRegressingOrProviderIncompatiblePromptProgress()
    {
        var first = "data: {\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":null}],\"prompt_progress\":{\"total\":12,\"cache\":4,\"processed\":8,\"time_ms\":40}}\n\n";
        var regressing = first
            + "data: {\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":null}],\"prompt_progress\":{\"total\":12,\"cache\":4,\"processed\":7,\"time_ms\":50}}\n\n";

        var regression = await Assert.ThrowsAsync<OpenAiChatStreamParser.ProviderStreamProtocolException>(() =>
            OpenAiChatStreamParser.ParseAsync(
                new MemoryStream(Encoding.UTF8.GetBytes(regressing)),
                telemetryDialect: OpenAiChatTelemetryDialect.LlamaCpp));
        Assert.Contains("regressing prompt progress", regression.Message, StringComparison.Ordinal);

        var wrongDialect = await Assert.ThrowsAsync<OpenAiChatStreamParser.ProviderStreamProtocolException>(() =>
            OpenAiChatStreamParser.ParseAsync(
                new MemoryStream(Encoding.UTF8.GetBytes(first)),
                telemetryDialect: OpenAiChatTelemetryDialect.Vllm,
                providerLabel: "vLLM"));
        Assert.Contains("unsupported prompt progress", wrongDialect.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RejectsPromptProgressAfterGeneratedOutputHasStarted()
    {
        var stream = Chunk("{\"content\":\"started\"}")
            + "data: {\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":null}],\"prompt_progress\":{\"total\":12,\"cache\":4,\"processed\":12,\"time_ms\":80}}\n\n";

        var exception = await Assert.ThrowsAsync<OpenAiChatStreamParser.ProviderStreamProtocolException>(() =>
            OpenAiChatStreamParser.ParseAsync(
                new MemoryStream(Encoding.UTF8.GetBytes(stream)),
                telemetryDialect: OpenAiChatTelemetryDialect.LlamaCpp));

        Assert.Contains("mixed prompt progress with generated output", exception.Message,
            StringComparison.Ordinal);
        Assert.Equal("started", exception.PartialTurn.Content);
    }

    [Fact]
    public async Task RejectsTelemetryTokenCountsThatCannotRoundTripThroughJsonSafely()
    {
        var tooLarge = ProviderTelemetryContract.MaxJsonSafeInteger + 1;
        var progressStream =
            $"data: {{\"choices\":[{{\"index\":0,\"delta\":{{}},\"finish_reason\":null}}],\"prompt_progress\":{{\"total\":{tooLarge},\"cache\":0,\"processed\":0,\"time_ms\":0}}}}\n\n";
        var progressFailure = await Assert.ThrowsAsync<
            OpenAiChatStreamParser.ProviderStreamProtocolException>(() =>
            OpenAiChatStreamParser.ParseAsync(
                new MemoryStream(Encoding.UTF8.GetBytes(progressStream)),
                telemetryDialect: OpenAiChatTelemetryDialect.LlamaCpp));
        Assert.Contains("invalid prompt progress", progressFailure.Message,
            StringComparison.Ordinal);

        var metricsStream = Chunk("{\"content\":\"complete\"}", "stop")
            + $"data: {{\"choices\":[],\"usage\":{{\"prompt_tokens\":1,\"completion_tokens\":1,\"total_tokens\":2}},\"timings\":{{\"cache_n\":{tooLarge},\"prompt_n\":0,\"prompt_ms\":1,\"predicted_n\":1,\"predicted_ms\":1}}}}\n\n"
            + Done;
        var metricsFailure = await Assert.ThrowsAsync<
            OpenAiChatStreamParser.ProviderStreamProtocolException>(() =>
            OpenAiChatStreamParser.ParseAsync(
                new MemoryStream(Encoding.UTF8.GetBytes(metricsStream)),
                telemetryDialect: OpenAiChatTelemetryDialect.LlamaCpp));
        Assert.Contains("performance metrics", metricsFailure.Message,
            StringComparison.Ordinal);
        Assert.Equal("complete", metricsFailure.PartialTurn.Content);
    }

    [Fact]
    public async Task PropagatesLengthAsCompletionLimitWithPartialOutputAndUsage()
    {
        var stream = Chunk("{\"reasoning_content\":\"unfinished thought\",\"content\":\"unfinished answer\"}")
            + Chunk("{}", "length")
            + "data: {\"choices\":[],\"usage\":{\"prompt_tokens\":12,\"completion_tokens\":4096,\"total_tokens\":4108}}\n\n"
            + Done;

        var exception = await Assert.ThrowsAsync<OpenAiChatStreamParser.ProviderCompletionLimitException>(() =>
            Parse(stream));

        Assert.Equal("unfinished thought", exception.PartialTurn.ReasoningContent);
        Assert.Equal("unfinished answer", exception.PartialTurn.Content);
        Assert.Equal(new OpenAiChatStreamParser.ProviderUsage(12, 4096, 4108), exception.Usage);
        Assert.Contains("completion-token budget", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task LengthInsideToolCallArgumentsReportsTheCutCallsWithTheirReceivedPrefix()
    {
        var stream = Chunk("{\"content\":\"Writing the file.\",\"tool_calls\":[{\"index\":0,\"id\":\"c1\",\"type\":\"function\",\"function\":{\"name\":\"exec\",\"arguments\":\"{\\\"command\\\":\\\"ls\\\"}\"}},{\"index\":1,\"id\":\"c2\",\"type\":\"function\",\"function\":{\"name\":\"file_create\",\"arguments\":\"{\\\"path\\\":\\\"a.txt\\\",\\\"content\\\":\\\"abc\"}}]}")
            + Chunk("{}", "length") + Done;

        var exception = await Assert.ThrowsAsync<OpenAiChatStreamParser.ProviderCompletionLimitException>(() =>
            Parse(stream));

        Assert.Equal("Writing the file.", exception.PartialTurn.Content);
        // Every call in the stopped response is reported, even one whose JSON looks complete.
        Assert.Equal(
            [new OpenAiChatStreamParser.ProviderToolCall("c1", "exec", "{\"command\":\"ls\"}"),
             new OpenAiChatStreamParser.ProviderToolCall("c2", "file_create", "{\"path\":\"a.txt\",\"content\":\"abc")],
            exception.CutToolCalls);
        var cut = ((IHarnessCompletionLimitFailure)exception).CutToolCalls;
        Assert.All(cut, call => Assert.True(call.CutByOutputLimit));
        Assert.Equal(["c1", "c2"], cut.Select(call => call.CallId));
    }

    // The call is kept under a stand-in, so that the model is told it was cut and the run goes on.
    [Fact]
    public async Task LengthBeforeAToolCallHasAnIdentityLeavesACallThatCanBeAnswered()
    {
        var stream = Chunk("{\"tool_calls\":[{\"index\":0,\"type\":\"function\",\"function\":{\"arguments\":\"{\"}}]}")
            + Chunk("{}", "length") + Done;

        var exception = await Assert.ThrowsAsync<OpenAiChatStreamParser.ProviderCompletionLimitException>(() =>
            Parse(stream));

        var cut = Assert.Single(exception.CutToolCalls);
        Assert.Equal((HarnessToolCall.Unnamed, "{"), (cut.Name, cut.ArgumentsJson));
        Assert.Matches("^[0-9a-f]{9}$", cut.Id);
        Assert.True(OutputLimitContinuation.CanRecover(exception, 0));
    }

    // Any of these is something a model can write, so none of them ends the run.
    [Theory]
    [InlineData("\"id\":\"a\",\"type\":\"function\",\"function\":{\"name\":\"\",\"arguments\":\"{}\"}", "a", HarnessToolCall.Unnamed)]
    [InlineData("\"id\":\"a\",\"type\":\"function\",\"function\":{\"arguments\":\"{}\"}", "a", HarnessToolCall.Unnamed)]
    [InlineData("\"id\":\"a\",\"type\":\"function\",\"function\":{\"name\":\" exec\\n\",\"arguments\":\"{}\"}", "a", "exec")]
    [InlineData("\"id\":\"\",\"type\":\"function\",\"function\":{\"name\":\"exec\",\"arguments\":\"{}\"}", null, "exec")]
    [InlineData("\"type\":\"function\",\"function\":{\"name\":\"exec\",\"arguments\":\"{}\"}", null, "exec")]
    public async Task ACallWithoutAUsableIdOrNameIsKept(string call, string? id, string name)
    {
        var turn = await Parse(Chunk("{\"tool_calls\":[{\"index\":0," + call + "}]}", "tool_calls") + Done);
        var received = Assert.Single(turn.ToolCalls);
        Assert.Equal((name, "{}"), (received.Name, received.ArgumentsJson));
        if (id is null) Assert.Matches("^[0-9a-f]{9}$", received.Id);
        else Assert.Equal(id, received.Id);
    }

    [Fact]
    public async Task CallsWithOneIdAreBothKeptAndAnnouncedOnce()
    {
        var starts = new List<string>();
        var stream = Chunk("{\"tool_calls\":[{\"index\":0,\"id\":\"same\",\"type\":\"function\",\"function\":{\"name\":\"exec\",\"arguments\":\"{}\"}},"
            + "{\"index\":1,\"id\":\"same\",\"type\":\"function\",\"function\":{\"name\":\"file_read\",\"arguments\":\"{}\"}}]}", "tool_calls") + Done;
        var turn = await OpenAiChatStreamParser.ParseAsync(new MemoryStream(Encoding.UTF8.GetBytes(stream)),
            onToolCallStarted: (call, _) => { starts.Add(call.Name); return ValueTask.CompletedTask; });
        Assert.Equal(["exec", "file_read"], turn.ToolCalls.Select(call => call.Name));
        Assert.Equal(["exec"], starts);
    }

    [Fact]
    public async Task LlamaCppCompletionLimitRetainsNativeCacheHitTelemetry()
    {
        var stream = Chunk("{\"content\":\"unfinished answer\"}")
            + Chunk("{}", "length")
            + "data: {\"choices\":[],\"usage\":{\"prompt_tokens\":12,\"completion_tokens\":4096,\"total_tokens\":4108},\"timings\":{\"cache_n\":7,\"prompt_n\":5,\"prompt_ms\":10,\"predicted_n\":4096,\"predicted_ms\":1000}}\n\n"
            + Done;

        var exception = await Assert.ThrowsAsync<
            OpenAiChatStreamParser.ProviderCompletionLimitException>(() =>
            OpenAiChatStreamParser.ParseAsync(
                new MemoryStream(Encoding.UTF8.GetBytes(stream)),
                telemetryDialect: OpenAiChatTelemetryDialect.LlamaCpp));

        Assert.Equal(
            new OpenAiChatStreamParser.ProviderUsage(12, 4096, 4108, 7),
            exception.Usage);
    }

    [Fact]
    public async Task UnknownFinishReasonRemainsAProtocolFailure()
    {
        var exception = await Assert.ThrowsAsync<OpenAiChatStreamParser.ProviderStreamProtocolException>(() =>
            Parse(Chunk("{\"content\":\"partial\"}", "content_filter") + Done));

        Assert.Contains("unsupported finish reason", exception.Message, StringComparison.Ordinal);
        Assert.Equal("partial", exception.PartialTurn.Content);
    }

    [Theory]
    [InlineData("-1")]
    [InlineData("13")]
    [InlineData("1.5")]
    [InlineData("\"7\"")]
    public async Task RejectsInvalidCachedPromptUsage(string cached)
    {
        await Reject(Chunk("{\"content\":\"complete\"}", "stop")
            + "data: {\"choices\":[],\"usage\":{\"prompt_tokens\":12,\"completion_tokens\":3,\"total_tokens\":15,\"prompt_tokens_details\":{\"cached_tokens\":"
            + cached + "}}}\n\n" + Done,
            "cached token usage");
    }

    [Theory]
    [InlineData("-1")]
    [InlineData("13")]
    [InlineData("1.5")]
    [InlineData("\"2\"")]
    public async Task RejectsInvalidCacheWritePromptUsage(string cacheWrite)
    {
        await Reject(Chunk("{\"content\":\"complete\"}", "stop")
            + "data: {\"choices\":[],\"usage\":{\"prompt_tokens\":12,\"completion_tokens\":3,\"total_tokens\":15,\"prompt_tokens_details\":{\"cached_tokens\":7,\"cache_write_tokens\":"
            + cacheWrite + "}}}\n\n" + Done,
            "cache-write token usage");
    }

    [Theory]
    [InlineData("-1")]
    [InlineData("13")]
    [InlineData("1.5")]
    [InlineData("\"2\"")]
    public async Task RejectsInvalidVllmCreatedCachePromptUsage(string cacheWrite)
    {
        var stream = Chunk("{\"content\":\"complete\"}", "stop")
            + "data: {\"choices\":[],\"usage\":{\"prompt_tokens\":12,\"completion_tokens\":3,\"total_tokens\":15,\"prompt_tokens_details\":{\"cached_tokens\":7,\"created_cache_tokens\":"
            + cacheWrite + "}}}\n\n" + Done;

        var exception = await Assert.ThrowsAnyAsync<InvalidOperationException>(() =>
            OpenAiChatStreamParser.ParseAsync(
                new MemoryStream(Encoding.UTF8.GetBytes(stream)),
                telemetryDialect: OpenAiChatTelemetryDialect.Vllm,
                providerLabel: "vLLM"));

        Assert.Contains("cache-write token usage", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MissingUsageRemainsUnknown() =>
        Assert.Null((await Parse(Chunk("{\"content\":\"complete\"}", "stop") + Done)).Usage);

    [Theory]
    [InlineData("{\"completion_tokens\":2,\"total_tokens\":2}")]
    [InlineData("{\"prompt_tokens\":1.5,\"completion_tokens\":2,\"total_tokens\":3}")]
    [InlineData("{\"prompt_tokens\":\"1\",\"completion_tokens\":2,\"total_tokens\":3}")]
    public async Task RejectsMissingOrMalformedCoreUsageFields(string usage)
    {
        await Reject(Chunk("{\"content\":\"complete\"}", "stop")
            + $"data: {{\"choices\":[],\"usage\":{usage}}}\n\n" + Done,
            "invalid token usage");
    }

    [Theory]
    [InlineData("-1", "0", "-1")]
    [InlineData("1", "2", "4")]
    [InlineData("9223372036854775807", "1", "0")]
    public async Task RejectsInvalidUsage(string prompt, string completion, string total)
    {
        await Reject(Chunk("{\"content\":\"complete\"}", "stop")
            + $"data: {{\"choices\":[],\"usage\":{{\"prompt_tokens\":{prompt},\"completion_tokens\":{completion},\"total_tokens\":{total}}}}}\n\n" + Done,
            "token usage");
    }

    [Fact]
    public async Task RejectsBytesAfterDoneInSameRead()
    {
        await Reject(
            "data: {\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\ndata: trailing\n\n",
            "after [DONE]");
    }

    [Fact]
    public async Task RejectsBytesAfterDoneInLaterRead()
    {
        var prefix = Encoding.UTF8.GetBytes(Chunk("{\"content\":\"complete\"}", "stop") + Done);
        var trailing = Encoding.UTF8.GetBytes("data: trailing\n\n");
        var exception = await Assert.ThrowsAnyAsync<InvalidOperationException>(() =>
            OpenAiChatStreamParser.ParseAsync(new SegmentedStream(prefix, trailing)));

        Assert.Contains("after [DONE]", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AllowsOnlyCrLfInLaterReadAfterDone()
    {
        var prefix = Encoding.UTF8.GetBytes(Chunk("{\"content\":\"complete\"}", "stop") + Done);
        var turn = await OpenAiChatStreamParser.ParseAsync(
            new SegmentedStream(prefix, Encoding.UTF8.GetBytes("\r\n\n")));

        Assert.Equal("complete", turn.Content);
    }

    [Fact]
    public async Task PostDoneDrainStillEnforcesTotalStreamLimitAcrossReads()
    {
        var prefix = Encoding.UTF8.GetBytes(Chunk("{\"content\":\"complete\"}", "stop") + Done);
        var remaining = OpenAiChatStreamParser.DefaultMaxStreamBytes - prefix.Length + 1;
        var padding = Enumerable.Range(0, (remaining + 8_191) / 8_192)
            .Select(index => Enumerable.Repeat((byte)'\n', Math.Min(8_192, remaining - index * 8_192)).ToArray())
            .ToArray();

        var exception = await Assert.ThrowsAnyAsync<InvalidOperationException>(() =>
            OpenAiChatStreamParser.ParseAsync(new SegmentedStream([prefix, .. padding])));

        Assert.Contains("stream limit", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AcceptsExactConfiguredStreamByteLimitAndRejectsOneMoreByte()
    {
        var stream = Chunk("{\"content\":\"complete\"}", "stop") + Done;
        var bytes = Encoding.UTF8.GetBytes(stream);

        var turn = await OpenAiChatStreamParser.ParseAsync(
            new MemoryStream(bytes), maxStreamBytes: bytes.Length);
        Assert.Equal("complete", turn.Content);

        var exception = await Assert.ThrowsAsync<OpenAiChatStreamParser.ProviderStreamProtocolException>(() =>
            OpenAiChatStreamParser.ParseAsync(
                new MemoryStream(bytes), maxStreamBytes: bytes.Length - 1));
        Assert.Contains($"{bytes.Length - 1}-byte stream limit", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RejectsInconsistentIdsNamesIndexesAndFinishReasons()
    {
        await Reject(
            Chunk("{\"tool_calls\":[{\"index\":0,\"id\":\"a\",\"type\":\"function\",\"function\":{\"name\":\"exec\",\"arguments\":\"{}\"}}]}")
            + Chunk("{\"tool_calls\":[{\"index\":0,\"id\":\"b\"}]}", "tool_calls") + Done, "changed");
        await Reject(
            Chunk("{\"tool_calls\":[{\"index\":0,\"id\":\"a\",\"type\":\"function\",\"function\":{\"name\":\"exec\",\"arguments\":\"{}\"}}]}")
            + Chunk("{\"tool_calls\":[{\"index\":0,\"function\":{\"name\":\"other\"}}]}", "tool_calls") + Done, "changed");
        await Reject(Chunk("{\"tool_calls\":[{\"index\":1}]}", "tool_calls") + Done, "out-of-order");
        await Reject(Chunk("{\"content\":\"x\"}", "tool_calls") + Done, "finish reason");
    }

    [Fact]
    public async Task EnforcesLineFrameStreamContentAndArgumentLimits()
    {
        await Reject("data: " + new string('x', OpenAiChatStreamParser.MaxLineBytes) + "\n\n", "line exceeded");
        var contentChunk = new string('x', 200_000);
        var contentStream = string.Concat(
            Enumerable.Repeat(
                Chunk("{\"content\":" + JsonSerializer.Serialize(contentChunk) + "}"),
                RunWorker.MaxAssistantContentBytes / contentChunk.Length));
        await Reject(
            contentStream + Chunk("{\"content\":" + JsonSerializer.Serialize(
                new string('x', RunWorker.MaxAssistantContentBytes % contentChunk.Length)) + "}")
            + Chunk("{\"content\":\"x\"}", "stop") + Done,
            "assistant content exceeded",
            2_621_440);
        await Reject(new string('\n', OpenAiChatStreamParser.DefaultMaxStreamBytes + 1), "stream limit");
    }

    // Oversized arguments no longer fail the provider turn: the call keeps its
    // identity, none of its argument text is retained, and Core answers it with an
    // actionable malformed-arguments receipt.
    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public async Task OversizedToolArgumentsAreCountedButNotRetained(int fragments)
    {
        var total = OpenAiChatStreamParser.MaxToolArgumentsBytes + 1 + fragments * 1000;
        var size = total / fragments;
        var parts = Enumerable.Range(0, fragments).Select(index => new string('x', index == fragments - 1 ? total - size * index : size)).ToArray();
        var stream = Chunk("{\"tool_calls\":[{\"index\":0,\"id\":\"a\",\"type\":\"function\",\"function\":{\"name\":\"file_create\",\"arguments\":"
                + System.Text.Json.JsonSerializer.Serialize(parts[0]) + "}}]}")
            + string.Concat(parts.Skip(1).Select(part => Chunk("{\"tool_calls\":[{\"index\":0,\"function\":{\"arguments\":"
                + System.Text.Json.JsonSerializer.Serialize(part) + "}}]}")))
            + Chunk("{\"tool_calls\":[{\"index\":1,\"id\":\"b\",\"type\":\"function\",\"function\":{\"name\":\"exec\",\"arguments\":\"{}\"}}]}", "tool_calls")
            + Done;
        var turn = await OpenAiChatStreamParser.ParseAsync(new MemoryStream(Encoding.UTF8.GetBytes(stream)));
        Assert.Equal(2, turn.ToolCalls.Count);
        var oversized = turn.ToolCalls[0];
        Assert.Equal(("a", "file_create", total), (oversized.Id, oversized.Name, oversized.OversizedArgumentBytes));
        Assert.Equal(HarnessToolCall.OversizedArgumentsPlaceholder(total), oversized.ArgumentsJson);
        Assert.True(oversized.ArgumentsJson.Length < 200);
        Assert.Equal(new OpenAiChatStreamParser.ProviderToolCall("b", "exec", "{}"), turn.ToolCalls[1]);
    }

    [Fact]
    public async Task CancellationStopsBlockedRead()
    {
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            OpenAiChatStreamParser.ParseAsync(new BlockingStream(), cancellationToken: cancellation.Token));
    }

    [Fact]
    public async Task CancellationCarriesAccumulatedReasoningAndContent()
    {
        var prefix = Encoding.UTF8.GetBytes(
            Chunk("{\"reasoning_content\":\"still thinking\",\"content\":\"partial answer\"}"));
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));

        var exception = await Assert.ThrowsAsync<OpenAiChatStreamParser.ProviderStreamCanceledException>(() =>
            OpenAiChatStreamParser.ParseAsync(
                new PrefixThenBlockingStream(prefix), cancellationToken: cancellation.Token));

        Assert.Equal("still thinking", exception.PartialTurn.ReasoningContent);
        Assert.Equal("partial answer", exception.PartialTurn.Content);
    }

    [Fact]
    public async Task ReportsActualResponseByteActivityForEachSuccessfulRead()
    {
        var first = Encoding.UTF8.GetBytes(Chunk("{\"content\":\"still \"}"));
        var second = Encoding.UTF8.GetBytes(Chunk("{\"content\":\"working\"}", "stop") + Done);
        var reads = new List<int>();

        var turn = await OpenAiChatStreamParser.ParseAsync(
            new SegmentedStream(first, second),
            onResponseBytes: reads.Add);

        Assert.Equal("still working", turn.Content);
        Assert.Equal([first.Length, second.Length], reads);
    }

    [Fact]
    public async Task ProtocolFailureCarriesAccumulatedReasoningAndContent()
    {
        var stream = Chunk("{\"reasoning_content\":\"still thinking\",\"content\":\"partial answer\"}")
            + "data: nope\n\n";

        var exception = await Assert.ThrowsAsync<OpenAiChatStreamParser.ProviderStreamProtocolException>(() =>
            Parse(stream));

        Assert.Contains("invalid JSON", exception.Message, StringComparison.Ordinal);
        Assert.Equal("still thinking", exception.PartialTurn.ReasoningContent);
        Assert.Equal("partial answer", exception.PartialTurn.Content);
    }

    [Fact]
    public async Task ContentDeltaCallbackFailureIsNotRelabeledAsProviderProtocolFailure()
    {
        var callbackFailure = new InvalidOperationException("subscriber failed");

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            OpenAiChatStreamParser.ParseAsync(
                new MemoryStream(Encoding.UTF8.GetBytes(Chunk("{\"content\":\"partial answer\"}") + Done)),
                (_, _) => ValueTask.FromException(callbackFailure)));

        Assert.Same(callbackFailure, exception);
        Assert.IsNotAssignableFrom<IHarnessProviderStreamFailure>(exception);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("false")]
    [InlineData("1")]
    [InlineData("\"text\"")]
    public async Task NonObjectChunkRetainsPartialOutputAsProtocolFailure(string json)
    {
        foreach (var dialect in Enum.GetValues<OpenAiChatTelemetryDialect>())
        {
            var stream = Chunk("{\"content\":\"partial answer\",\"reasoning_content\":\"thinking\"}")
                + "data: " + json + "\n\n";
            var exception = await Assert.ThrowsAsync<OpenAiChatStreamParser.ProviderStreamProtocolException>(() =>
                OpenAiChatStreamParser.ParseAsync(
                    new MemoryStream(Encoding.UTF8.GetBytes(stream)), telemetryDialect: dialect));

            Assert.Equal("partial answer", exception.PartialTurn.Content);
            Assert.Equal("thinking", exception.PartialTurn.ReasoningContent);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TransportReadFailureRetainsPartialOutputThroughAdapterBoundary(bool httpFailure)
    {
        Exception failure = httpFailure ? new HttpRequestException("disconnected") : new IOException("disconnected");
        var prefix = Encoding.UTF8.GetBytes(
            Chunk("{\"content\":\"partial answer\",\"reasoning_content\":\"thinking\"}"));

        var exception = await Assert.ThrowsAsync<OpenAiChatStreamParser.ProviderStreamUnavailableException>(() =>
            OpenAiCompatibleFailureBoundary.InvokeAsync(
                () => OpenAiChatStreamParser.ParseAsync(new PrefixThenBlockingStream(prefix, failure)),
                "provider unavailable", CancellationToken.None));

        Assert.Same(failure, exception.InnerException);
        var partial = Assert.IsAssignableFrom<IHarnessProviderStreamFailure>(exception).PartialTurn;
        Assert.Equal("partial answer", partial.Content);
        Assert.Equal("thinking", partial.ReasoningContent);
        Assert.IsNotAssignableFrom<IHarnessProviderStreamCancellation>(exception);
    }

    [Fact]
    public async Task CallbackIoFailureIsNotRelabeledAsTransportFailure()
    {
        var failure = new IOException("subscriber failed");
        var exception = await Assert.ThrowsAsync<IOException>(() =>
            OpenAiChatStreamParser.ParseAsync(
                new MemoryStream(Encoding.UTF8.GetBytes(Chunk("{\"content\":\"answer\"}"))),
                (_, _) => ValueTask.FromException(failure)));

        Assert.Same(failure, exception);
        Assert.IsNotAssignableFrom<IHarnessProviderStreamFailure>(exception);
    }

    // r1 §9: a mid-stream error event (TensorFold: `data: {"error":{...}}` then
    // [DONE]) is the provider's own failure report, not a malformed choices frame.
    [Theory]
    [InlineData(nameof(OpenAiChatTelemetryDialect.Standard))]
    [InlineData(nameof(OpenAiChatTelemetryDialect.LlamaCpp))]
    [InlineData(nameof(OpenAiChatTelemetryDialect.Vllm))]
    [InlineData(nameof(OpenAiChatTelemetryDialect.TensorFold))]
    public async Task ProviderErrorEventSurfacesItsBoundedMessageAndKeepsPartialOutput(string dialectName)
    {
        var dialect = Enum.Parse<OpenAiChatTelemetryDialect>(dialectName);
        var stream = Chunk("{\"reasoning_content\":\"think\"}") + Chunk("{\"content\":\"partial\"}")
            + "data: {\"error\":{\"message\":\"the prompt is 9 tokens, beyond the context window\","
            + "\"type\":\"invalid_request_error\",\"param\":\"messages\",\"code\":\"context_length_exceeded\"}}\n\n"
            + Done;

        var failure = await Assert.ThrowsAsync<OpenAiChatStreamParser.ProviderStreamErrorException>(() =>
            OpenAiChatStreamParser.ParseAsync(new MemoryStream(Encoding.UTF8.GetBytes(stream)),
                providerLabel: "TensorFold", telemetryDialect: dialect));

        Assert.Equal("TensorFold reported a stream error (invalid_request_error, context_length_exceeded): "
            + "the prompt is 9 tokens, beyond the context window", failure.Message);
        Assert.IsAssignableFrom<ProviderUnavailableException>(failure);
        var partial = ((IHarnessProviderStreamFailure)failure).PartialTurn;
        Assert.Equal("partial", partial.Content);
        Assert.Equal("think", partial.ReasoningContent);
        Assert.Equal(failure.Message, RunWorker.FailureText(failure));
    }

    [Theory]
    [InlineData("\"not found\"", "Provider reported a stream error: not found")]
    [InlineData("{\"message\":\"boom\",\"type\":\"server_error\"}", "Provider reported a stream error (server_error): boom")]
    [InlineData("{\"code\":500,\"message\":\" spaced \"}", "Provider reported a stream error (500): spaced")]
    [InlineData("{\"type\":\"server_error\"}", "Provider reported a stream error (server_error).")]
    [InlineData("{\"message\":42,\"type\":[]}", "Provider reported a stream error.")]
    [InlineData("{\"message\":\"\\uD800 bad\"}", "Provider reported a stream error.")]
    [InlineData("[]", "Provider reported a stream error.")]
    public async Task ProviderErrorEventShapesProduceContentSafeDiagnostics(string error, string expected)
    {
        var failure = await Assert.ThrowsAsync<OpenAiChatStreamParser.ProviderStreamErrorException>(() =>
            OpenAiChatStreamParser.ParseAsync(new MemoryStream(Encoding.UTF8.GetBytes(
                "data: {\"error\":" + error + "}\n\n" + Done)), providerLabel: "Provider"));
        Assert.Equal(expected, failure.Message);
        Assert.Null(((IHarnessProviderStreamFailure)failure).PartialTurn.Content);
    }

    [Fact]
    public async Task ProviderErrorMessageIsBoundedAndANullErrorFieldIsNotAnError()
    {
        var failure = await Assert.ThrowsAsync<OpenAiChatStreamParser.ProviderStreamErrorException>(() =>
            OpenAiChatStreamParser.ParseAsync(new MemoryStream(Encoding.UTF8.GetBytes(
                "data: {\"error\":{\"message\":\"" + new string('x', 5000) + "\"}}\n\n" + Done))));
        Assert.True(failure.Message.Length <= OpenAiChatStreamParser.MaxReportedErrorCharacters + 64);
        Assert.EndsWith(new string('x', 100), failure.Message, StringComparison.Ordinal);

        var turn = await Parse("data: {\"error\":null,\"choices\":[{\"index\":0,\"delta\":{\"content\":\"ok\"},\"finish_reason\":\"stop\"}]}\n\n" + Done);
        Assert.Equal("ok", turn.Content);
    }

    private static Task<OpenAiChatStreamParser.ProviderTurn> Parse(string value) =>
        OpenAiChatStreamParser.ParseAsync(new MemoryStream(Encoding.UTF8.GetBytes(value)));

    private static async Task Reject(
        string stream,
        string expected,
        int maxStreamBytes = OpenAiChatStreamParser.DefaultMaxStreamBytes)
    {
        var exception = await Assert.ThrowsAnyAsync<InvalidOperationException>(() =>
            OpenAiChatStreamParser.ParseAsync(
                new MemoryStream(Encoding.UTF8.GetBytes(stream)),
                maxStreamBytes: maxStreamBytes));
        Assert.Contains(expected, exception.Message, StringComparison.Ordinal);
    }

    private static string Chunk(string delta, string? finish = null) =>
        "data: {\"choices\":[{\"index\":0,\"delta\":" + delta + ",\"finish_reason\":"
        + (finish is null ? "null" : $"\"{finish}\"") + "}]}\n\n";
    private const string Done = "data: [DONE]\n\n";

    private sealed class OneByteStream(byte[] bytes) : Stream
    {
        private int _position;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => bytes.Length;
        public override long Position { get => _position; set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_position == bytes.Length) return ValueTask.FromResult(0);
            buffer.Span[0] = bytes[_position++];
            return ValueTask.FromResult(1);
        }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class SegmentedStream(params byte[][] segments) : Stream
    {
        private int _index;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => segments.Sum(segment => segment.Length);
        public override long Position { get; set; }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_index == segments.Length) return ValueTask.FromResult(0);
            var segment = segments[_index++];
            segment.CopyTo(buffer);
            Position += segment.Length;
            return ValueTask.FromResult(segment.Length);
        }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class BlockingStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        { await Task.Delay(Timeout.Infinite, cancellationToken); return 0; }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class PrefixThenBlockingStream(byte[] prefix, Exception? failure = null) : Stream
    {
        private bool _sent;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!_sent)
            {
                _sent = true;
                prefix.CopyTo(buffer);
                return prefix.Length;
            }
            if (failure is not null) throw failure;
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
