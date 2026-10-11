using System.Net;
using System.Text;
using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

public sealed class FailedToolProviderReplayTests
{
    [Theory]
    [InlineData("{\"command\":")]
    [InlineData("[1]")]
    [InlineData("null")]
    public async Task TensorFoldCountingAndGenerationReceiveTheSameSafeHistory(string arguments)
    {
        var requests = new List<(string Path, string Messages)>();
        var factory = new TensorFoldTestHttpClientFactory(async (request, _) =>
        {
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            var messages = body.RootElement.GetProperty("messages");
            var assistant = Assert.Single(messages.EnumerateArray(), m => m.GetProperty("role").GetString() == "assistant");
            Assert.Equal("same-id", assistant.GetProperty("tool_calls")[0].GetProperty("id").GetString());
            Assert.Equal("{}", assistant.GetProperty("tool_calls")[0].GetProperty("function").GetProperty("arguments").GetString());
            var tool = Assert.Single(messages.EnumerateArray(), m => m.GetProperty("role").GetString() == "tool");
            Assert.Equal("same-id", tool.GetProperty("tool_call_id").GetString());
            using var result = JsonDocument.Parse(tool.GetProperty("content").GetString()!);
            Assert.Equal(arguments, result.RootElement.GetProperty("harnessReplay").GetProperty("receivedArguments").GetString());
            Assert.Equal("Original rejected tool result", result.RootElement.GetProperty("receivedResult").GetString());
            var path = request.RequestUri!.AbsolutePath;
            requests.Add((path, messages.GetRawText()));
            if (path.EndsWith("/v1/tokenize", StringComparison.Ordinal))
                return TensorFoldTestHttpClientFactory.Json("""
                    {"count":80,"model":"selected-model","context_length":524288,"harness_tokenizer_version":1}
                    """);
            Assert.EndsWith("/v1/chat/completions", path, StringComparison.Ordinal);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""
                data: {"choices":[{"index":0,"delta":{"content":"Recovered"},"finish_reason":null}]}

                data: {"choices":[{"index":0,"delta":{},"finish_reason":"stop"}],"usage":{"prompt_tokens":80,"completion_tokens":1,"total_tokens":81}}

                data: [DONE]

                """ + "\n\n", Encoding.UTF8, "text/event-stream") };
        });
        var run = Guid.NewGuid(); var time = DateTime.UtcNow;
        var history = HarnessTranscript.Create("Policy",
            [new HarnessDurableMessage(Guid.NewGuid(), run, 0, "user", "Continue", time)],
            [new HarnessDurableToolExecution(Guid.NewGuid(), run, 1, "same-id", "exec", arguments,
                "Original rejected tool result", false, Guid.NewGuid(), null, time)]);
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
