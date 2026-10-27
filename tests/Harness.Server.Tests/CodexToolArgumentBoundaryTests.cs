using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

public sealed partial class CodexAppServerClientTests
{
    [Theory]
    [InlineData(false, 65_522, 'x')]
    [InlineData(true, 65_522, 'x')]
    [InlineData(false, 65_523, 'x')]
    [InlineData(true, 65_523, 'x')]
    [InlineData(false, 40_000, 'é')]
    [InlineData(true, 40_000, 'é')]
    public async Task NativeArgumentBoundaryPreservesReceiptsSiblingCallsAndReplay(
        bool ordered, int contentLength, char character)
    {
        var jsonOptions = new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
        var arguments = JsonSerializer.Serialize(new { command = new string(character, contentLength) }, jsonOptions);
        var argumentBytes = Encoding.UTF8.GetByteCount(arguments);
        var oversized = argumentBytes > HarnessProviderLimits.MaxToolArgumentsBytes;
        var observed = new List<HarnessToolCall>();
        var preceding = new List<HarnessOutputItem>();
        var factory = RuntimeFactory(async process =>
        {
            using var start = await process.ReadClientMessageAsync();
            await ReplyAsync(process, start, new { thread = new { id = "thread-bound" } });
            using var turn = await process.ReadClientMessageAsync();
            await ReplyAsync(process, turn, new { turn = new { id = "turn-bound", status = "inProgress", items = Array.Empty<object>() } });
            await process.WriteServerMessageAsync(new
            {
                method = "item/completed",
                @params = new { threadId = "thread-bound", turnId = "turn-bound", item = new { id = "before", type = "agentMessage", text = "Before the call." } }
            });
            using var argumentDocument = JsonDocument.Parse(arguments);
            await process.WriteRawServerLineAsync(JsonSerializer.Serialize(new
            {
                id = "request-bound",
                method = "item/tool/call",
                @params = new { threadId = "thread-bound", turnId = "turn-bound", callId = "call-bound", tool = ExecTool.Name, arguments = argumentDocument.RootElement }
            }, jsonOptions));
            using var response = await process.ReadClientMessageAsync();
            Assert.Equal("request-bound", response.RootElement.GetProperty("id").GetString());
            Assert.False(response.RootElement.TryGetProperty("error", out _));
            var result = response.RootElement.GetProperty("result");
            Assert.Equal(!oversized, result.GetProperty("success").GetBoolean());
            if (oversized)
            {
                var text = Assert.Single(result.GetProperty("contentItems").EnumerateArray()).GetProperty("text").GetString()!;
                Assert.Contains($"{argumentBytes} bytes", text, StringComparison.Ordinal);
                Assert.Contains("no tool ran", text, StringComparison.Ordinal);
            }

            await process.WriteServerMessageAsync(new
            {
                id = "request-small",
                method = "item/tool/call",
                @params = new { threadId = "thread-bound", turnId = "turn-bound", callId = "call-small", tool = ExecTool.Name, arguments = new { command = "true" } }
            });
            using var sibling = await process.ReadClientMessageAsync();
            Assert.Equal("request-small", sibling.RootElement.GetProperty("id").GetString());
            Assert.True(sibling.RootElement.GetProperty("result").GetProperty("success").GetBoolean());
            await process.WriteServerMessageAsync(new
            {
                method = "turn/completed",
                @params = new { threadId = "thread-bound", turn = new { id = "turn-bound", status = "completed", items = Array.Empty<object>() } }
            });
            await process.ServerLifetime;
        });
        await using var runtime = new CodexAppServerRuntime(new CodexAppServerClient(factory));
        var adapter = new CodexProviderAdapter(runtime, new CodexSettings("/unused", "/unused", CodexSettings.DefaultRequiredVersion), new TestCodexAuthenticationScopeStore());
        var provider = new ProviderConfig(Guid.NewGuid(), Guid.NewGuid(), "Codex", ProviderTypes.Codex,
            null, "test", TimeSpan.FromSeconds(5), true, 0);
        Task<HarnessToolResult> Handle(HarnessToolCall call)
        {
            ProviderResultContract.ValidateToolCall(call);
            observed.Add(call);
            if (call.OversizedArgumentBytes is not null)
            {
                var admission = RunWorker.AdmitToolCall(call, "Codex", HarnessToolCatalog.All);
                Assert.NotNull(admission.Error);
                return Task.FromResult(new HarnessToolResult(admission.Error, false));
            }
            return Task.FromResult(new HarnessToolResult("ok", true));
        }
        var result = await adapter.ExecuteTurnAsync(provider, new HarnessTurnRequest(
            [HarnessMessage.User("test boundary")], provider.Model, Tools: [ExecTool.ToolDefinition],
            ToolCallback: ordered ? null : (call, _) => Handle(call),
            OrderedToolCallback: ordered ? (invocation, _) =>
            {
                preceding.AddRange(invocation.PrecedingOutput);
                return Handle(invocation.Call);
            }
        : null), TestContext.Current.CancellationToken);

        Assert.Equal(HarnessFinishReason.Completed, result.FinishReason);
        Assert.Equal(["call-bound", "call-small"], observed.Select(call => call.CallId));
        Assert.Null(observed[1].OversizedArgumentBytes);
        if (ordered) Assert.Equal("Before the call.", Assert.Single(preceding).Content);
        if (oversized)
        {
            Assert.Equal(argumentBytes, observed[0].OversizedArgumentBytes);
            var placeholder = HarnessToolCall.OversizedArgumentsPlaceholder(argumentBytes);
            Assert.Equal(placeholder, observed[0].ArgumentsJson);
            Assert.DoesNotContain(new string(character, 100), observed[0].ArgumentsJson, StringComparison.Ordinal);
            var replay = ToolCallReplay.Create(observed[0]);
            Assert.Equal("{}", replay.Call.ArgumentsJson);
            using var receipt = JsonDocument.Parse(replay.ResultContent("failed receipt"));
            Assert.Equal(placeholder, receipt.RootElement.GetProperty("harnessReplay").GetProperty("receivedArguments").GetString());
            Assert.Equal("failed receipt", receipt.RootElement.GetProperty("receivedResult").GetString());
        }
        else
        {
            Assert.Null(observed[0].OversizedArgumentBytes);
            Assert.Equal(arguments, observed[0].ArgumentsJson);
        }
    }

    [Fact]
    public async Task NativeMissingArgumentsRemainsAProtocolFailure()
    {
        var factory = RuntimeFactory(async process =>
        {
            using var start = await process.ReadClientMessageAsync();
            await ReplyAsync(process, start, new { thread = new { id = "thread-missing" } });
            using var turn = await process.ReadClientMessageAsync();
            await ReplyAsync(process, turn, new { turn = new { id = "turn-missing", status = "inProgress", items = Array.Empty<object>() } });
            await process.WriteServerMessageAsync(new
            {
                id = "request-missing",
                method = "item/tool/call",
                @params = new { threadId = "thread-missing", turnId = "turn-missing", callId = "call-missing", tool = ExecTool.Name }
            });
            using var response = await process.ReadClientMessageAsync();
            Assert.Equal("request-missing", response.RootElement.GetProperty("id").GetString());
            Assert.Equal(-32602, response.RootElement.GetProperty("error").GetProperty("code").GetInt32());
            await process.ServerLifetime;
        });
        await using var runtime = new CodexAppServerRuntime(new CodexAppServerClient(factory));
        var error = await Assert.ThrowsAsync<CodexAppServerProtocolException>(() => runtime.ExecuteAsync(
            CodexAppServerLaunchOptions.Default, ClientInfo, new("test"),
            (_, _) => throw new InvalidOperationException("An incomplete call must not execute."), TimeSpan.FromSeconds(5),
            cancellationToken: TestContext.Current.CancellationToken));
        Assert.Contains("omitted dynamic-tool arguments", error.Message, StringComparison.Ordinal);
    }
}
