using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

public sealed partial class CodexAppServerClientTests
{
    [Theory]
    [InlineData(null, false)]
    [InlineData(null, true)]
    [InlineData("other", false)]
    [InlineData("other", true)]
    [InlineData("functions", false)]
    [InlineData("functions", true)]
    [InlineData("", false)]
    [InlineData("", true)]
    public async Task RuntimeDynamicToolCallbacksRequireRootNamespace(
        string? toolNamespace, bool ordered)
    {
        var callbacks = 0;
        var factory = RuntimeFactory(async process =>
        {
            using var start = await process.ReadClientMessageAsync();
            var tool = Assert.Single(start.RootElement.GetProperty("params")
                .GetProperty("dynamicTools").EnumerateArray());
            Assert.Equal("function", tool.GetProperty("type").GetString());
            Assert.Equal("exec", tool.GetProperty("name").GetString());
            await ReplyAsync(process, start, new { thread = new { id = "thread-namespace" } });
            using var turn = await process.ReadClientMessageAsync();
            await ReplyAsync(process, turn, new
            {
                turn = new { id = "turn-namespace", status = "inProgress", items = Array.Empty<object>() }
            });
            await process.WriteServerMessageAsync(new
            {
                id = "request-namespace",
                method = "item/tool/call",
                @params = new
                {
                    threadId = "thread-namespace",
                    turnId = "turn-namespace",
                    callId = "call-namespace",
                    @namespace = toolNamespace,
                    tool = "exec",
                    arguments = new { }
                }
            });
            using var response = await process.ReadClientMessageAsync();
            Assert.Equal("request-namespace", response.RootElement.GetProperty("id").GetString());
            if (toolNamespace is null)
            {
                Assert.True(response.RootElement.GetProperty("result").GetProperty("success").GetBoolean());
                await process.WriteServerMessageAsync(new
                {
                    method = "turn/completed",
                    @params = new
                    {
                        threadId = "thread-namespace",
                        turn = new { id = "turn-namespace", status = "completed", items = Array.Empty<object>() }
                    }
                });
            }
            else
            {
                Assert.Equal(-32602, response.RootElement.GetProperty("error").GetProperty("code").GetInt32());
                using var interrupt = await process.ReadClientMessageAsync();
                Assert.Equal("turn/interrupt", interrupt.RootElement.GetProperty("method").GetString());
                Assert.Equal("turn-namespace", interrupt.RootElement.GetProperty("params").GetProperty("turnId").GetString());
                await ReplyAsync(process, interrupt, new { });
            }
            await process.ServerLifetime;
        });
        await using var runtime = new CodexAppServerRuntime(new CodexAppServerClient(factory));
        using var schema = JsonDocument.Parse("{\"type\":\"object\"}");
        var execution = new CodexAppServerExecution("hello",
            DynamicTools: [new("function", "exec", "Execute a command", schema.RootElement.Clone())]);

        Task<CodexAppServerProtocol.DynamicToolCallResponse> Callback(
            CodexAppServerProtocol.DynamicToolCallParams call, CancellationToken token)
        {
            Interlocked.Increment(ref callbacks);
            Assert.Null(call.Namespace);
            Assert.Equal("exec", call.Tool);
            return Task.FromResult(new CodexAppServerProtocol.DynamicToolCallResponse(
                [CodexAppServerProtocol.DynamicToolCallOutputContentItem.FromText("executed")], true));
        }

        var pending = ordered
            ? runtime.ExecuteOrderedAsync(CodexAppServerLaunchOptions.Default, ClientInfo,
                execution, (call, _, token) => Callback(call, token), timeout: TimeSpan.FromSeconds(5))
            : runtime.ExecuteAsync(CodexAppServerLaunchOptions.Default, ClientInfo,
                execution, Callback, timeout: TimeSpan.FromSeconds(5));
        if (toolNamespace is null)
        {
            var result = await pending;
            Assert.Equal("completed", result.Status);
            Assert.Equal(1, callbacks);
        }
        else
        {
            var error = await Assert.ThrowsAsync<CodexAppServerProtocolException>(() => pending);
            Assert.Contains("namespace", error.Message, StringComparison.Ordinal);
            Assert.Equal(0, callbacks);
        }
    }
}
