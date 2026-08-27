using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

public sealed class CodexProviderAdapterTests
{
    [Fact]
    public void DurableContextMappingPreservesOrderedRolesToolCallsAndResults()
    {
        var messages = new object[]
        {
            new Dictionary<string, object?> { ["role"] = "system", ["content"] = "policy" },
            new Dictionary<string, object?> { ["role"] = "user", ["content"] = "question" },
            new Dictionary<string, object?>
            {
                ["role"] = "assistant",
                ["content"] = "working",
                ["tool_calls"] = new[]
                {
                    new
                    {
                        id = "call-1", type = "function",
                        function = new { name = "exec", arguments = "{\"command\":\"true\"}" }
                    }
                }
            },
            new Dictionary<string, object?>
            {
                ["role"] = "tool", ["tool_call_id"] = "call-1", ["content"] = "ok"
            },
            new Dictionary<string, object?> { ["role"] = "assistant", ["content"] = "done" }
        };

        var mapped = RunWorker.ToProviderTurnMessages(messages);

        Assert.Equal(["system", "user", "assistant", "tool", "assistant"],
            mapped.Select(message => message.Role));
        Assert.Equal(["policy", "question", "working", "ok", "done"],
            mapped.Select(message => message.Content));
        var call = Assert.Single(mapped[2].ToolCalls!);
        Assert.Equal("call-1", call.ProviderCallId);
        Assert.Equal("exec", call.Name);
        Assert.Equal("true", call.Arguments.GetProperty("command").GetString());
        Assert.Equal("call-1", mapped[3].ProviderToolCallId);
    }

    [Fact]
    public void NewNativeThreadReceivesFullDurableTranscript()
    {
        var durableTranscript = new[]
        {
            new ProviderTurnMessage("system", "policy"),
            new ProviderTurnMessage("user", "old question"),
            new ProviderTurnMessage("assistant", "old answer"),
            new ProviderTurnMessage("user", "new question")
        };

        var selected = RunWorker.SelectCodexTurnMessages(
            durableTranscript,
            [new ProviderTurnMessage("user", "new question")],
            providerThreadId: null);

        Assert.Equal(durableTranscript, selected);
    }

    [Fact]
    public void ResumedNativeThreadReceivesOnlyCurrentRunInput()
    {
        var durableTranscript = new[]
        {
            new ProviderTurnMessage("system", "policy"),
            new ProviderTurnMessage("user", "old question"),
            new ProviderTurnMessage("assistant", "old answer"),
            new ProviderTurnMessage("user", "new question")
        };
        var currentRun = new[] { new ProviderTurnMessage("user", "new question") };

        var selected = RunWorker.SelectCodexTurnMessages(
            durableTranscript, currentRun, "thread-existing");

        var message = Assert.Single(selected);
        Assert.Equal("user", message.Role);
        Assert.Equal("new question", message.Content);
    }

    [Fact]
    public void ResumedNativeThreadWithoutCurrentRunInputFailsClosed()
    {
        var exception = Assert.Throws<InvalidOperationException>(() =>
            RunWorker.SelectCodexTurnMessages(
                [new ProviderTurnMessage("user", "old question")],
                [],
                "thread-existing"));

        Assert.Equal("Codex turn has no new input for its native thread.", exception.Message);
    }

    [Fact]
    public void TerminalPreambleRetryContainsOnlyNewCorrection()
    {
        var message = Assert.Single(RunWorker.CodexCorrectiveRetryMessages());

        Assert.Equal("user", message.Role);
        Assert.Contains("made no tool call", message.Content, StringComparison.Ordinal);
    }

    [Fact]
    public void NativeToolDeclarationsAreTheExactExistingHarnessToolSet()
    {
        var tools = LlamaCppRequestBuilder.ProviderTurnTools;

        Assert.Equal(
            [ExecTool.Name, ExecStatusTool.Name, ExecCancelTool.Name,
             FileTools.ReadName, FileTools.EditName, FileTools.CreateName,
             MemoryTools.SearchName, MemoryTools.GetName, MemoryTools.WriteName],
            tools.Select(tool => tool.Name));
        Assert.All(tools, tool =>
        {
            Assert.False(string.IsNullOrWhiteSpace(tool.Description));
            Assert.Equal("object", tool.InputSchema.GetProperty("type").GetString());
            Assert.False(tool.InputSchema.GetProperty("additionalProperties").GetBoolean());
        });
    }

    [Fact]
    public void CatalogResolvesCodexNativeTurnExecutorWithoutChangingLegacyHttpResolution()
    {
        var httpFactory = new UnexpectedHttpClientFactory();
        var contextService = new LlamaCppContextService(
            httpFactory,
            new LlamaCppSettings(new Uri("http://legacy.invalid/"), "legacy-model", TimeSpan.FromSeconds(30)),
            new StaticRuntimeSettingsAccessor(4096));
        var llamaCpp = new LlamaCppProviderAdapter(
            contextService, new ProviderStatusProbe(httpFactory), new OpenAiChatTransport(httpFactory));
        var vllm = new VllmProviderAdapter(
            contextService, new ProviderStatusProbe(httpFactory), new OpenAiChatTransport(httpFactory));
        var codex = new CodexProviderAdapter(
            new RecordingRuntime(), new CodexSettings("/codex", "/codex-home", "codex-cli 0.149.0"));
        var catalog = new ProviderAdapterCatalog(llamaCpp, vllm, codex);

        Assert.Same(llamaCpp, catalog.Resolve(ProviderTypes.LlamaCpp));
        Assert.Same(codex, catalog.ResolveTurnExecutor(ProviderTypes.Codex));
        Assert.Equal(ProviderTypes.LlamaCpp, catalog.ResolveTurnExecutor(ProviderTypes.LlamaCpp).ProviderType);
        Assert.Throws<UnsupportedProviderTypeException>(() => catalog.Resolve(ProviderTypes.Codex));
    }

    [Fact]
    public async Task ExecutesResumedNativeTurnWithOrderedMessagesToolsIdsDeltasAndNullableUsage()
    {
        using var argumentsDocument = JsonDocument.Parse("{\"q\":\"needle\"}");
        using var schemaDocument = JsonDocument.Parse("{\"type\":\"object\",\"required\":[\"q\"]}");
        var runtime = new RecordingRuntime(argumentsDocument.RootElement.Clone());
        var adapter = new CodexProviderAdapter(
            runtime, new CodexSettings("/opt/codex", "/state/codex", "codex-cli 0.149.0"));
        var provider = new ProviderConfig(
            Guid.NewGuid(), Guid.NewGuid(), "Codex subscription", ProviderTypes.Codex,
            null, "gpt-codex", TimeSpan.FromSeconds(42), true, 0);
        var contentDeltas = new List<string>();
        var reasoningDeltas = new List<string>();
        ProviderTurnToolCall? observedCall = null;
        using var cancellation = new CancellationTokenSource();

        var result = await adapter.ExecuteTurnAsync(
            provider,
            new ProviderTurnRequest(
                [
                    new ProviderTurnMessage("system", "follow policy"),
                    new ProviderTurnMessage("user", "find it")
                ],
                "gpt-codex",
                "thread-existing",
                [new ProviderTurnToolDeclaration("lookup", "Find a value", schemaDocument.RootElement.Clone())],
                (call, token) =>
                {
                    Assert.Equal(cancellation.Token, token);
                    observedCall = call;
                    return Task.FromResult(new ProviderTurnToolResult("tool-ok", true));
                },
                delta => { contentDeltas.Add(delta); return ValueTask.CompletedTask; },
                delta => { reasoningDeltas.Add(delta); return ValueTask.CompletedTask; },
                "/workspace",
                ReasoningEffort: "high"),
            cancellation.Token);

        Assert.Equal("/opt/codex", runtime.LaunchOptions!.FileName);
        Assert.Equal("/workspace", runtime.LaunchOptions.WorkingDirectory);
        Assert.Equal("/state/codex", runtime.LaunchOptions.Environment!["CODEX_HOME"]);
        Assert.Equal("thread-existing", runtime.Execution!.ThreadId);
        Assert.Equal("gpt-codex", runtime.Execution.Model);
        Assert.Equal("high", runtime.Execution.ReasoningEffort);
        Assert.Equal("/workspace", runtime.Execution.Cwd);
        var tool = Assert.Single(runtime.Execution.DynamicTools!);
        Assert.Equal("lookup", tool.Name);
        Assert.Equal("Find a value", tool.Description);
        Assert.Equal("object", tool.InputSchema.GetProperty("type").GetString());

        using var prompt = JsonDocument.Parse(runtime.Execution.Prompt);
        var messages = prompt.RootElement.GetProperty("messages");
        Assert.Equal(2, messages.GetArrayLength());
        Assert.Equal("system", messages[0].GetProperty("role").GetString());
        Assert.Equal("follow policy", messages[0].GetProperty("content").GetString());
        Assert.Equal("user", messages[1].GetProperty("role").GetString());
        Assert.Equal("find it", messages[1].GetProperty("content").GetString());

        Assert.NotNull(observedCall);
        Assert.Equal("call-native-1", observedCall.ProviderCallId);
        Assert.Equal("lookup", observedCall.Name);
        Assert.Equal("needle", observedCall.Arguments.GetProperty("q").GetString());
        Assert.Equal("tool-ok", runtime.ToolResponse!.ContentItems.Single().Text);
        Assert.True(runtime.ToolResponse.Success);
        Assert.Equal(["answer"], contentDeltas);
        Assert.Equal(["consider"], reasoningDeltas);
        Assert.Equal("thread-existing", result.ProviderThreadId);
        Assert.Equal("turn-native-1", result.ProviderTurnId);
        Assert.Equal("answer", result.AssistantContent);
        Assert.Equal("consider", result.ReasoningContent);
        Assert.Null(result.Usage.PromptTokens);
        Assert.Null(result.Usage.CompletionTokens);
        Assert.Null(result.Usage.CachedPromptTokens);
        Assert.Empty(result.ToolCalls);
    }

    [Fact]
    public async Task NativeToolFailureIsReturnedToCodexWithoutFailingTheProviderTurn()
    {
        using var arguments = JsonDocument.Parse("{}");
        using var schema = JsonDocument.Parse("{\"type\":\"object\"}");
        var runtime = new RecordingRuntime(arguments.RootElement.Clone());
        var adapter = new CodexProviderAdapter(
            runtime, new CodexSettings("/opt/codex", "/state/codex", "codex-cli 0.149.0"));
        var provider = new ProviderConfig(
            Guid.NewGuid(), Guid.NewGuid(), "Codex subscription", ProviderTypes.Codex,
            null, "gpt-codex", TimeSpan.FromSeconds(42), true, 0);

        var result = await adapter.ExecuteTurnAsync(
            provider,
            new ProviderTurnRequest(
                [new ProviderTurnMessage("user", "try it")],
                "gpt-codex",
                "thread-existing",
                [new ProviderTurnToolDeclaration(
                    "lookup", "Find a value", schema.RootElement.Clone())],
                (_, _) => Task.FromResult(
                    new ProviderTurnToolResult("{\"error\":\"not found\"}", false))),
            CancellationToken.None);

        Assert.NotNull(runtime.ToolResponse);
        Assert.False(runtime.ToolResponse.Success);
        Assert.Equal("{\"error\":\"not found\"}",
            Assert.Single(runtime.ToolResponse.ContentItems).Text);
        Assert.Equal("completed", result.FinishReason);
    }

    private sealed class RecordingRuntime(JsonElement? arguments = null) : ICodexAppServerRuntime
    {
        internal CodexAppServerLaunchOptions? LaunchOptions { get; private set; }
        internal CodexAppServerExecution? Execution { get; private set; }
        internal CodexAppServerProtocol.DynamicToolCallResponse? ToolResponse { get; private set; }

        public async Task<CodexAppServerResult> ExecuteAsync(
            CodexAppServerLaunchOptions launchOptions,
            CodexAppServerProtocol.ClientInfo clientInfo,
            CodexAppServerExecution execution,
            Func<CodexAppServerProtocol.DynamicToolCallParams, CancellationToken,
                Task<CodexAppServerProtocol.DynamicToolCallResponse>>? dynamicToolHandler = null,
            TimeSpan? timeout = null,
            Func<string, ValueTask>? onContentDelta = null,
            Func<string, ValueTask>? onReasoningDelta = null,
            CancellationToken cancellationToken = default)
        {
            LaunchOptions = launchOptions;
            Execution = execution;
            Assert.Equal("harness", clientInfo.Name);
            Assert.Equal(TimeSpan.FromSeconds(42), timeout);
            if (dynamicToolHandler is not null)
            {
                ToolResponse = await dynamicToolHandler(
                    new CodexAppServerProtocol.DynamicToolCallParams(
                        "thread-existing", "turn-native-1", "call-native-1", null, "lookup",
                        arguments ?? JsonDocument.Parse("{}").RootElement.Clone()),
                    cancellationToken);
            }
            if (onReasoningDelta is not null) await onReasoningDelta("consider");
            if (onContentDelta is not null) await onContentDelta("answer");
            return new(
                "thread-existing", "turn-native-1", "completed", "answer", "consider", []);
        }
    }

    private sealed class UnexpectedHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) =>
            throw new InvalidOperationException("HTTP calls are not expected.");
    }
}
