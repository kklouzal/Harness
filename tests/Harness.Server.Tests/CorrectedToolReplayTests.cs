using System.Net;
using System.Text;
using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

// A call Harness ran in corrected form is replayed to every provider format as
// the provider originally sent it (identity, name and argument text), with the
// correction note only in its tool result. Uncorrected history is unchanged.
public sealed class CorrectedToolReplayTests
{
    private const string ReceivedName = "File-Read";
    private const string ReceivedArguments = "{ \"path\": \"a.txt\", \"start_line\": \"2\" }";
    private const string StoredResult = "{\"outcome\":\"success\",\"content\":\"line two\"}";
    private const string Note = "Harness corrected this call before running it. Next time send: tool name 'file_read' (not 'File-Read'); start_line as JSON 2 (not the string \"2\").";

    private static List<HarnessMessage> History(bool corrected)
    {
        var run = Guid.NewGuid();
        var time = DateTime.UtcNow;
        // The durable reader projects a corrected row to these model-facing values.
        var tool = corrected
            ? new HarnessDurableToolExecution(Guid.NewGuid(), run, 1, "corrected-id", FileTools.ReadName, ReceivedArguments,
                ToolCallNormalizer.WithNote(StoredResult, Note), false, Guid.NewGuid(), null, time, ReceivedName)
            : new HarnessDurableToolExecution(Guid.NewGuid(), run, 1, "corrected-id", FileTools.ReadName, ReceivedArguments,
                StoredResult, false, Guid.NewGuid(), null, time);
        return HarnessTranscript.Create("Policy",
            [new HarnessDurableMessage(Guid.NewGuid(), run, 0, "user", "Continue", time)], [tool]);
    }

    [Fact]
    public void OpenAiCompatibleFormatsReplayTheReceivedCallAndNotedResult()
    {
        var history = History(corrected: true);
        var call = Assert.Single(history.Single(message => message.Kind == HarnessMessageKind.Assistant).ToolCalls);
        Assert.Equal((ReceivedName, ReceivedArguments, FileTools.ReadName), (call.Name, call.ArgumentsJson, call.ToolName));
        foreach (var payload in new[]
                 {
                     OpenAiCompatibleRequestBuilder.SerializeChatRequest("model", history, true, 64),
                     OpenAiCompatibleRequestBuilder.SerializeApplyTemplateRequest(history),
                     OpenAiCompatibleRequestBuilder.SerializeVllmTokenizeRequest("model", history, "auto")
                 })
        {
            using var document = JsonDocument.Parse(payload);
            var messages = document.RootElement.GetProperty("messages").EnumerateArray().ToArray();
            var function = Assert.Single(messages, message => message.GetProperty("role").GetString() == "assistant")
                .GetProperty("tool_calls")[0].GetProperty("function");
            Assert.Equal(ReceivedName, function.GetProperty("name").GetString());
            Assert.Equal(ReceivedArguments, function.GetProperty("arguments").GetString());
            var result = Assert.Single(messages, message => message.GetProperty("role").GetString() == "tool");
            Assert.Equal("corrected-id", result.GetProperty("tool_call_id").GetString());
            using var content = JsonDocument.Parse(result.GetProperty("content").GetString()!);
            Assert.Equal("line two", content.RootElement.GetProperty("content").GetString());
            Assert.Equal(Note, content.RootElement.GetProperty(ToolCallNormalizer.NoteProperty).GetString());
            Assert.DoesNotContain("executedName", Encoding.UTF8.GetString(payload), StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void CodexHistoryReplaysTheReceivedCallAndNotedResult()
    {
        var history = History(corrected: true);
        history.Add(HarnessMessage.User("Next request"));
        var projection = CodexMessageTranslator.Translate(history, resumedThread: false);
        var items = projection.HistoryItems!.Select(item => item.GetRawText()).ToArray();
        var call = Assert.Single(projection.HistoryItems!, item => item.GetProperty("type").GetString() == "function_call");
        Assert.Equal(ReceivedName, call.GetProperty("name").GetString());
        Assert.Equal(ReceivedArguments, call.GetProperty("arguments").GetString());
        var output = Assert.Single(projection.HistoryItems!, item => item.GetProperty("type").GetString() == "function_call_output");
        Assert.Equal(ToolCallNormalizer.WithNote(StoredResult, Note), output.GetProperty("output").GetString());
        Assert.DoesNotContain(items, item => item.Contains("\"name\":\"file_read\"", StringComparison.Ordinal));
    }

    [Fact]
    public void UncorrectedHistoryIsByteIdenticalToTheStoredCall()
    {
        var history = History(corrected: false);
        var call = Assert.Single(history.Single(message => message.Kind == HarnessMessageKind.Assistant).ToolCalls);
        Assert.Null(call.ExecutedName);
        Assert.Equal(new HarnessToolCall("corrected-id", FileTools.ReadName, ReceivedArguments), call);
        Assert.Equal(StoredResult, history.Single(message => message.Kind == HarnessMessageKind.ToolResult).Content);
    }

    [Fact]
    public async Task TensorFoldCountingAndGenerationReceiveTheSameCorrectedHistory()
    {
        var requests = new List<(string Path, string Messages)>();
        var factory = new TensorFoldTestHttpClientFactory(async (request, _) =>
        {
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            var messages = body.RootElement.GetProperty("messages");
            var function = Assert.Single(messages.EnumerateArray(), m => m.GetProperty("role").GetString() == "assistant")
                .GetProperty("tool_calls")[0].GetProperty("function");
            Assert.Equal(ReceivedName, function.GetProperty("name").GetString());
            Assert.Equal(ReceivedArguments, function.GetProperty("arguments").GetString());
            var path = request.RequestUri!.AbsolutePath;
            requests.Add((path, messages.GetRawText()));
            if (path.EndsWith("/v1/tokenize", StringComparison.Ordinal))
                return TensorFoldTestHttpClientFactory.Json("""
                    {"count":80,"model":"selected-model","context_length":524288,"harness_tokenizer_version":1}
                    """);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""
                data: {"choices":[{"index":0,"delta":{"content":"Recovered"},"finish_reason":null}]}

                data: {"choices":[{"index":0,"delta":{},"finish_reason":"stop"}],"usage":{"prompt_tokens":80,"completion_tokens":1,"total_tokens":81}}

                data: [DONE]

                """ + "\n\n", Encoding.UTF8, "text/event-stream") };
        });
        var history = History(corrected: true);
        var adapter = TensorFoldProviderAdapterTests.CreateAdapter(factory, ThinkingTestConfiguration.UnavailableMetadata());
        var provider = TensorFoldContextServiceTests.Provider() with { ConfigurationJson = ThinkingTestConfiguration.Boolean };
        Assert.Equal(80, await adapter.CountPromptTokensAsync(provider, history, HarnessToolChoice.Auto,
            HarnessToolCatalog.All, TestContext.Current.CancellationToken));
        var turn = await adapter.TurnExecutor.ExecuteTurnAsync(provider,
            new(history, provider.Model, Tools: HarnessToolCatalog.All, MaxCompletionTokens: 16, ToolChoice: HarnessToolChoice.Auto),
            TestContext.Current.CancellationToken);
        Assert.Equal("Recovered", turn.AssistantContent);
        Assert.Equal(2, requests.Count);
        Assert.Equal(requests[0].Messages, requests[1].Messages);
    }
}
