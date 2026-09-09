using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

public sealed class CodexProviderAdapterTests
{
    [Fact]
    public void NewThreadTranslationPreservesInstructionsOrderedMessagesToolCallsAndResults()
    {
        HarnessMessage[] messages =
        {
            HarnessMessage.Instruction("policy"),
            HarnessMessage.User("question"),
            HarnessMessage.Assistant("working",
                [new HarnessToolCall("call-1", "exec", "{\"command\":\"true\"}")]),
            HarnessMessage.ToolResult("call-1", "ok"),
            HarnessMessage.Assistant("done"),
            HarnessMessage.User("follow up")
        };

        var projection = CodexMessageTranslator.Translate(messages, resumedThread: false);

        Assert.Equal("policy", projection.DeveloperInstructions);
        Assert.Equal("follow up", projection.UserText);
        Assert.Equal(
            ["message", "message", "function_call", "function_call_output", "message"],
            projection.HistoryItems.Select(item => item.GetProperty("type").GetString()));
        Assert.Equal("user", projection.HistoryItems[0].GetProperty("role").GetString());
        Assert.Equal("assistant", projection.HistoryItems[1].GetProperty("role").GetString());
        Assert.Equal("call-1", projection.HistoryItems[2].GetProperty("call_id").GetString());
        Assert.Equal("exec", projection.HistoryItems[2].GetProperty("name").GetString());
        Assert.Equal("call-1", projection.HistoryItems[3].GetProperty("call_id").GetString());
        Assert.Equal("ok", projection.HistoryItems[3].GetProperty("output").GetString());
    }

    [Fact]
    public void CheckpointRestartUsesEntireSettledHistoryWithoutReplayingTheLastUserInput()
    {
        HarnessMessage[] history =
        [
            HarnessMessage.Instruction("policy"),
            HarnessMessage.User("implement the change"),
            HarnessMessage.Assistant(null, [new HarnessToolCall("write", "exec", "{}")]),
            HarnessMessage.ToolResult("write", "already written"),
            HarnessMessage.Assistant(null, [new HarnessToolCall("compact", "context_compact", "{}")]),
            HarnessMessage.ToolResult("compact", "{\"outcome\":\"compacted\"}")
        ];

        var projection = CodexMessageTranslator.Translate(
            history, resumedThread: false, contextCheckpointResume: true);

        Assert.Equal("policy", projection.DeveloperInstructions);
        Assert.Equal(CodexMessageTranslator.ContextCheckpointResumeInput, projection.UserText);
        Assert.Equal(5, projection.HistoryItems.Count);
        Assert.Equal("function_call_output", projection.HistoryItems[^1].GetProperty("type").GetString());
        Assert.Equal("compact", projection.HistoryItems[^1].GetProperty("call_id").GetString());
        Assert.Equal("{\"outcome\":\"compacted\"}", projection.HistoryItems[^1].GetProperty("output").GetString());
        Assert.Equal("already written", projection.HistoryItems[2].GetProperty("output").GetString());
        Assert.Throws<InvalidOperationException>(() => CodexMessageTranslator.Translate(
            history, resumedThread: true, contextCheckpointResume: true));
        Assert.Throws<InvalidOperationException>(() => CodexMessageTranslator.Translate(
            history, resumedThread: false));
    }

    [Fact]
    public void NewNativeThreadReceivesFullDurableTranscript()
    {
        var durableTranscript = new[]
        {
            HarnessMessage.Instruction("policy"),
            HarnessMessage.User("old question"),
            HarnessMessage.Assistant("old answer"),
            HarnessMessage.User("new question")
        };

        var selected = RunWorker.SelectNativeTurnMessages(
            durableTranscript,
            [HarnessMessage.User("new question")],
            continuationId: null);

        Assert.Equal(durableTranscript, selected);
    }

    [Fact]
    public void ResumedNativeThreadReceivesOnlyCurrentRunInput()
    {
        var durableTranscript = new[]
        {
            HarnessMessage.Instruction("policy"),
            HarnessMessage.User("old question"),
            HarnessMessage.Assistant("old answer"),
            HarnessMessage.User("new question")
        };
        var currentRun = new[] { HarnessMessage.User("new question") };

        var selected = RunWorker.SelectNativeTurnMessages(
            durableTranscript, currentRun, "thread-existing");

        var message = Assert.Single(selected);
        Assert.Equal(HarnessMessageKind.User, message.Kind);
        Assert.Equal("new question", message.Content);
    }

    [Fact]
    public void ResumedNativeThreadWithoutCurrentRunInputFailsClosed()
    {
        var exception = Assert.Throws<InvalidOperationException>(() =>
            RunWorker.SelectNativeTurnMessages(
                [HarnessMessage.User("old question")],
                [],
                "thread-existing"));

        Assert.Equal("Provider turn has no new input for its native continuation.", exception.Message);
    }

    [Fact]
    public void TerminalPreambleRetryContainsOnlyNewCorrection()
    {
        var message = Assert.Single(RunWorker.NativeCorrectiveRetryMessages());

        Assert.Equal(HarnessMessageKind.User, message.Kind);
        Assert.Contains("made no tool call", message.Content, StringComparison.Ordinal);
    }

    [Fact]
    public void NativeToolDeclarationsAreTheExactExistingHarnessToolSet()
    {
        var tools = HarnessToolCatalog.All;

        Assert.Equal(
            [ExecTool.Name, PlaywrightPageTool.Name, ExecInteractiveTool.Name, ExecStatusTool.Name, ExecHistoryTool.Name, ExecCancelTool.Name,
             ContextTools.StatusName, ContextTools.CompactName,
             FileTools.ListName, FileTools.SearchName, FileTools.ReadName, FileTools.EditName, FileTools.CreateName,
             AttachFileTool.Name, TextToSpeechTool.Name, ImageGenerateTool.Name, MediaViewTool.Name, SkillLookupTool.Name,
             MemoryTools.SearchName, MemoryTools.GetName, MemoryTools.ListName, MemoryTools.EditName,
             CronTools.ListName, CronTools.EditName, YieldUntilTool.Name, AskUserTool.Name,
             SubagentTools.CreateName, SubagentTools.StatusName, SubagentTools.CancelName, SubagentTools.WaitName],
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
        var contextService = new OpenAiCompatibleContextService(httpFactory);
        var embeddingTransport = new OpenAiEmbeddingTransport(httpFactory);
        var llamaCpp = new LlamaCppProviderAdapter(
            contextService, new ProviderStatusProbe(httpFactory), new OpenAiChatTransport(httpFactory),
            embeddingTransport);
        var vllm = new VllmProviderAdapter(
            contextService, new ProviderStatusProbe(httpFactory), new OpenAiChatTransport(httpFactory),
            embeddingTransport);
        var codex = new CodexProviderAdapter(
            new RecordingRuntime(), new CodexSettings("/codex", "/codex-home", "codex-cli 0.149.0"));
        var catalog = new ProviderAdapterCatalog([llamaCpp, vllm, codex]);

        Assert.Same(llamaCpp, catalog.ResolvePlugin(ProviderTypes.LlamaCpp));
        Assert.Same(codex, catalog.ResolveCapability<IProviderChatCapability>(
            ProviderTypes.Codex).TurnExecutor);
        Assert.Equal(
            ProviderTypes.LlamaCpp,
            catalog.ResolveCapability<IProviderChatCapability>(
                ProviderTypes.LlamaCpp).TurnExecutor.ProviderType);
        Assert.Throws<UnsupportedProviderCapabilityException>(() =>
            catalog.ResolveCapability<IProviderTextCompletionCapability>(ProviderTypes.Codex));
        Assert.IsAssignableFrom<IProviderRuntimeSystemMessageCapability>(llamaCpp);
        Assert.IsAssignableFrom<IProviderRuntimeSystemMessageCapability>(vllm);
        Assert.False(catalog.TryResolveCapability<IProviderRuntimeSystemMessageCapability>(
            ProviderTypes.Codex, out _));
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
        var toolLifecycle = new List<string>();
        var composition = new List<bool>();
        IReadOnlyList<HarnessOutputItem>? completedOutput = null;
        HarnessToolCall? observedCall = null;
        using var cancellation = new CancellationTokenSource();

        Action<HarnessTurnUsage> usageObserver = _ => { };
        var result = await adapter.ExecuteTurnAsync(
            provider,
            new HarnessTurnRequest(
                [HarnessMessage.User("find it")],
                "gpt-codex",
                "thread-existing",
                [new HarnessToolDefinition("lookup", "Find a value", schemaDocument.RootElement.Clone())],
                (call, token) =>
                {
                    Assert.Equal(cancellation.Token, token);
                    toolLifecycle.Add("executed");
                    observedCall = call;
                    return Task.FromResult(new HarnessToolResult("tool-ok", true));
                },
                delta => { contentDeltas.Add(delta); return ValueTask.CompletedTask; },
                delta => { reasoningDeltas.Add(delta); return ValueTask.CompletedTask; },
                "/workspace",
                ReasoningEffort: "high",
                ToolCallStartedCallback: call =>
                {
                    toolLifecycle.Add($"started:{call.CallId}:{call.Name}");
                    return ValueTask.CompletedTask;
                },
                OutputCompletedCallback: (output, token) =>
                {
                    Assert.Equal(cancellation.Token, token);
                    completedOutput = output;
                    return Task.CompletedTask;
                },
                ToolCompositionCallback: active =>
                {
                    composition.Add(active);
                    return ValueTask.CompletedTask;
                },
                UsageUpdatedCallback: usageObserver),
            cancellation.Token);

        Assert.Same(usageObserver, runtime.Execution!.UsageUpdatedCallback);
        Assert.Equal("/opt/codex", runtime.LaunchOptions!.FileName);
        Assert.Null(runtime.LaunchOptions.WorkingDirectory);
        Assert.Equal("/state/codex", runtime.LaunchOptions.Environment!["CODEX_HOME"]);
        Assert.Equal("thread-existing", runtime.Execution!.ThreadId);
        Assert.Equal("gpt-codex", runtime.Execution.Model);
        Assert.Equal("high", runtime.Execution.ReasoningEffort);
        Assert.Equal(new[] { true, false }, composition);
        Assert.Collection(completedOutput!,
            item => { Assert.True(item.Reasoning); Assert.Equal("consider", item.Content); },
            item => { Assert.False(item.Reasoning); Assert.Equal("answer", item.Content); });
        Assert.Equal("/workspace", runtime.Execution.Cwd);
        var tool = Assert.Single(runtime.Execution.DynamicTools!);
        Assert.Equal("lookup", tool.Name);
        Assert.Equal("Find a value", tool.Description);
        Assert.Equal("object", tool.InputSchema.GetProperty("type").GetString());

        Assert.Equal("find it", runtime.Execution.UserText);
        Assert.Null(runtime.Execution.DeveloperInstructions);
        Assert.Empty(runtime.Execution.HistoryItems!);

        Assert.NotNull(observedCall);
        Assert.Equal("call-native-1", observedCall.CallId);
        Assert.Equal("lookup", observedCall.Name);
        using var observedArguments = JsonDocument.Parse(observedCall.ArgumentsJson);
        Assert.Equal("needle", observedArguments.RootElement.GetProperty("q").GetString());
        Assert.Equal("tool-ok", runtime.ToolResponse!.ContentItems.Single().Text);
        Assert.True(runtime.ToolResponse.Success);
        Assert.Equal(["started:call-native-1:lookup", "executed"], toolLifecycle);
        Assert.Equal(["answer"], contentDeltas);
        Assert.Equal(["consider"], reasoningDeltas);
        Assert.Equal("thread-existing", result.ContinuationId);
        Assert.Equal("turn-native-1", result.NativeTurnId);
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
            new HarnessTurnRequest(
                [HarnessMessage.User("try it")],
                "gpt-codex",
                "thread-existing",
                [new HarnessToolDefinition(
                    "lookup", "Find a value", schema.RootElement.Clone())],
                (_, _) => Task.FromResult(
                    new HarnessToolResult("{\"error\":\"not found\"}", false))),
            CancellationToken.None);

        Assert.NotNull(runtime.ToolResponse);
        Assert.False(runtime.ToolResponse.Success);
        Assert.Equal("{\"error\":\"not found\"}",
            Assert.Single(runtime.ToolResponse.ContentItems).Text);
        Assert.Equal(HarnessFinishReason.Completed, result.FinishReason);
    }

    [Fact]
    public async Task AdapterPreservesCodexCacheReadAndWriteUsageInNeutralTurnResult()
    {
        var runtime = new RecordingRuntime(
            usage: new HarnessTurnUsage(200, 12, 160, 20));
        var adapter = new CodexProviderAdapter(
            runtime, new CodexSettings("/opt/codex", "/state/codex", "codex-cli 0.149.0"));
        var provider = new ProviderConfig(
            Guid.NewGuid(), Guid.NewGuid(), "Codex subscription", ProviderTypes.Codex,
            null, "gpt-codex", TimeSpan.FromSeconds(42), true, 0);

        var result = await adapter.ExecuteTurnAsync(
            provider,
            new HarnessTurnRequest(
                [HarnessMessage.User("answer")],
                provider.Model,
                PromptCaching: HarnessPromptCaching.PreferReuse),
            CancellationToken.None);

        Assert.Equal(new HarnessTurnUsage(200, 12, 160, 20), result.Usage);
    }

    [Fact]
    public async Task IdentifiedAccountContinuationScopeSurvivesRuntimeRestart()
    {
        var accountService = new MutableAccountService
        {
            Status = new CodexAccountStatus(
                "chatgpt", "owner@example.test", "plus", true, false, "runtime-a")
        };
        var adapter = new CodexProviderAdapter(
            new RecordingRuntime(),
            new CodexSettings("/opt/codex", "/state/codex", "codex-cli 0.149.0"),
            accountService);
        var provider = new ProviderConfig(
            Guid.NewGuid(), Guid.NewGuid(), "Codex subscription", ProviderTypes.Codex,
            null, "gpt-codex", TimeSpan.FromSeconds(42), true, 0);

        var first = await adapter.GetContinuationScopeAsync(provider, CancellationToken.None);
        var repeated = await adapter.GetContinuationScopeAsync(provider, CancellationToken.None);
        Assert.Equal(first, repeated);
        Assert.Matches("^[0-9a-f]{64}$", first);

        accountService.Status = accountService.Status with { RuntimeIdentity = "runtime-b" };
        var restarted = await adapter.GetContinuationScopeAsync(provider, CancellationToken.None);
        Assert.Equal(first, restarted);

        accountService.Status = accountService.Status with { PlanType = "pro" };
        Assert.Equal(first,
            await adapter.GetContinuationScopeAsync(provider, CancellationToken.None));

        accountService.Status = accountService.Status with { Email = "OWNER@example.test" };
        Assert.NotEqual(first,
            await adapter.GetContinuationScopeAsync(provider, CancellationToken.None));

        accountService.Status = accountService.Status with { Email = "other@example.test" };
        Assert.NotEqual(first,
            await adapter.GetContinuationScopeAsync(provider, CancellationToken.None));

        accountService.Status = accountService.Status with
        {
            Email = "owner@example.test",
            UsesCodexManagedCredentials = false
        };
        Assert.NotEqual(first,
            await adapter.GetContinuationScopeAsync(provider, CancellationToken.None));

        accountService.Status = new CodexAccountStatus(null, null, null, null, true, "runtime-b");
        await Assert.ThrowsAsync<ProviderUnavailableException>(() =>
            adapter.GetContinuationScopeAsync(provider, CancellationToken.None));
    }

    [Fact]
    public async Task UnidentifiedAuthenticatedAccountContinuationScopeRemainsRuntimeBound()
    {
        var accountService = new MutableAccountService
        {
            Status = new CodexAccountStatus(
                "apiKey", null, null, false, false, "runtime-a")
        };
        var adapter = new CodexProviderAdapter(
            new RecordingRuntime(),
            new CodexSettings("/opt/codex", "/state/codex", "codex-cli 0.149.0"),
            accountService);
        var provider = new ProviderConfig(
            Guid.NewGuid(), Guid.NewGuid(), "Codex API key", ProviderTypes.Codex,
            null, "gpt-codex", TimeSpan.FromSeconds(42), true, 0);

        var first = await adapter.GetContinuationScopeAsync(provider, CancellationToken.None);
        accountService.Status = accountService.Status with { RuntimeIdentity = "runtime-b" };
        Assert.NotEqual(first,
            await adapter.GetContinuationScopeAsync(provider, CancellationToken.None));

        accountService.Status = accountService.Status with { RuntimeIdentity = null };
        await Assert.ThrowsAsync<ProviderUnavailableException>(() =>
            adapter.GetContinuationScopeAsync(provider, CancellationToken.None));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AdapterPropagatesContextCheckpointForBothToolCallbackContracts(bool ordered)
    {
        var runtime = new RecordingRuntime();
        var adapter = new CodexProviderAdapter(
            runtime, new CodexSettings("/opt/codex", "/state/codex", "codex-cli 0.149.0"));
        var provider = new ProviderConfig(
            Guid.NewGuid(), Guid.NewGuid(), "Codex", ProviderTypes.Codex,
            null, "gpt-codex", TimeSpan.FromSeconds(42), true, 0);
        using var schema = JsonDocument.Parse("{\"type\":\"object\"}");
        var request = new HarnessTurnRequest(
            [HarnessMessage.User("compact")], "gpt-codex",
            Tools: [new HarnessToolDefinition("lookup", "lookup", schema.RootElement.Clone())],
            ToolCallback: ordered ? null : (_, _) => Task.FromResult(
                new HarnessToolResult("pending", true, ContextCheckpointRequested: true)),
            OrderedToolCallback: ordered ? (_, _) => Task.FromResult(
                new HarnessToolResult("pending", true, ContextCheckpointRequested: true)) : null,
            ContextCheckpointResume: true);

        var result = await adapter.ExecuteTurnAsync(provider, request, CancellationToken.None);

        Assert.True(runtime.ToolResponse!.ContextCheckpointRequested);
        Assert.Equal(CodexMessageTranslator.ContextCheckpointResumeInput, runtime.Execution!.UserText);
        Assert.Single(runtime.Execution.HistoryItems!);
        Assert.True(result.ContextCheckpoint);
        Assert.Equal(HarnessFinishReason.Completed, result.FinishReason);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AdapterDeliversVisualResultsForBothCallbackContracts(bool ordered)
    {
        var runtime = new RecordingRuntime();
        var adapter = new CodexProviderAdapter(runtime,
            new CodexSettings("/opt/codex", "/state/codex", "codex-cli 0.149.0"));
        var provider = new ProviderConfig(Guid.NewGuid(), Guid.NewGuid(), "Codex", ProviderTypes.Codex,
            null, "gpt-codex", TimeSpan.FromSeconds(42), true, 0);
        var image = new HarnessImageInput("data:image/png;base64," + Convert.ToBase64String(GeneratedImageSanitizerTests.CreatePng(false)));
        var toolResult = new HarnessToolResult("visual receipt", true, Image: image);
        await adapter.ExecuteTurnAsync(provider, new HarnessTurnRequest(
            [HarnessMessage.User("inspect")], "gpt-codex", Tools: [MediaViewTool.ToolDefinition],
            ToolCallback: ordered ? null : (_, _) => Task.FromResult(toolResult),
            OrderedToolCallback: ordered ? (_, _) => Task.FromResult(toolResult) : null), CancellationToken.None);
        Assert.True(adapter.SupportsImageToolResults);
        Assert.Collection(runtime.ToolResponse!.ContentItems,
            item => Assert.Equal("visual receipt", item.Text),
            item => { Assert.Equal("inputImage", item.Type); Assert.Equal(image.DataUrl, item.ImageUrl); });
    }

    private sealed class RecordingRuntime(
        JsonElement? arguments = null,
        HarnessTurnUsage? usage = null) : ICodexAppServerRuntime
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
            if (execution.OutputCompletedCallback is not null)
                await execution.OutputCompletedCallback(
                    [new(true, "consider"), new(false, "answer")], cancellationToken);
            if (execution.ToolCompositionCallback is not null)
            {
                await execution.ToolCompositionCallback(true);
                await execution.ToolCompositionCallback(false);
            }
            return new(
                "thread-existing", "turn-native-1", "completed", "answer", "consider", [],
                Usage: usage,
                ContextCheckpoint: ToolResponse?.ContextCheckpointRequested == true);
        }
    }

    private sealed class UnexpectedHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) =>
            throw new InvalidOperationException("HTTP calls are not expected.");
    }

    private sealed class MutableAccountService : ICodexAccountService
    {
        internal required CodexAccountStatus Status { get; set; }

        public Task<CodexAccountStatus> ReadAccountAsync(
            CancellationToken cancellationToken = default) => Task.FromResult(Status);

        public Task<CodexAppServerProtocol.ModelListResponse> ListModelsAsync(
            string? cursor = null,
            uint? limit = null,
            bool? includeHidden = null,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<CodexDeviceCodeLogin> StartDeviceCodeLoginAsync(
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<CodexLoginCompletion> PollLoginCompletionAsync(
            string loginId,
            TimeSpan wait,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
