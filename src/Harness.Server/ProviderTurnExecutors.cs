using System.Text.Json;
using System.Security.Cryptography;
using System.ComponentModel;

internal static class CodexFailureBoundary
{
    internal static async Task<T> InvokeAsync<T>(
        Func<Task<T>> operation,
        string unavailableMessage,
        CancellationToken callerToken)
    {
        try
        {
            return await operation();
        }
        catch (Exception exception) when (
            exception is not IHarnessProviderStreamFailure
            && (exception is IOException or Win32Exception or TimeoutException
                || exception is OperationCanceledException
                    && !callerToken.IsCancellationRequested))
        {
            throw new ProviderUnavailableException(unavailableMessage, exception);
        }
    }
}

// The native worker's side (Execution/NativeWorkerHost.cs): this launches the CLI, so it runs only in an owner's
// Pod. The server speaks to it through CodexWorkerProviderAdapter, which declares the descriptor below.
internal sealed class CodexProviderAdapter(
    ICodexAppServerRuntime runtime,
    CodexSettings settings,
    ICodexAuthenticationScopeStore authenticationScope,
    ICodexAccountService? accountService = null) :
    IProviderTurnExecutor,
    IProviderHealthCapability,
    IProviderModelCatalogCapability,
    IProviderNativeContinuationCapability,
    IProviderAuthenticationCapability,
    INativeAccountOperations
{
    private static readonly CodexAppServerProtocol.ClientInfo ClientInfo =
        new("harness", "1", "Harness");
    internal static readonly ProviderPluginDescriptor PluginDescriptor = new(
        ProviderTypes.Codex,
        "Codex",
        ProviderCapabilities.Chat | ProviderCapabilities.Streaming |
        ProviderCapabilities.Tools | ProviderCapabilities.InlineToolExecution |
        ProviderCapabilities.ReasoningEffortSelection | ProviderCapabilities.NativeContinuation |
        ProviderCapabilities.ModelCatalog | ProviderCapabilities.Health |
        ProviderCapabilities.Authentication |
        ProviderCapabilities.InteractiveAuthentication |
        ProviderCapabilities.PromptCaching |
        ProviderCapabilities.RunSteering,
        []);

    public string ProviderType => ProviderTypes.Codex;
    public bool SupportsGoalGuidance => true;
    public bool SupportsImageToolResults => true;

    public async Task<HarnessProviderModelSupport> GetModelSupportAsync(
        ProviderConfig provider, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (provider.Type != ProviderType)
            throw new ArgumentException("Provider type does not match this executor.", nameof(provider));
        if (accountService is null)
            return new(SupportsImageToolResults, false);

        var models = await CodexFailureBoundary.InvokeAsync(
            () => ListVisibleTextModelsAsync(accountService, provider.RequestTimeout,
                cancellationToken, includeHidden: true, includeNonText: true),
            "Codex model support is unavailable.", cancellationToken);
        var matches = models.Where(model =>
            string.Equals(model.Id, provider.Model, StringComparison.Ordinal)
            || string.Equals(model.Name, provider.Model, StringComparison.Ordinal)).Take(2).ToArray();
        if (matches.Length > 1)
            throw new CodexAppServerProtocolException(
                "Codex model identifier matches multiple catalog entries.");
        if (matches.Length == 1 && !matches[0].InputModalities!.Contains("text", StringComparer.Ordinal))
            throw new ProviderUnavailableException(
                "The selected Codex model does not support the text input required by Harness.");
        // Missing metadata retains transport support without claiming model proof.
        // Native continuation owns reasoning replay; video is not a native input.
        return new(matches.Length == 0 || matches[0].InputModalities!.Contains("image", StringComparer.Ordinal),
            false, ProviderReasoningReplayPolicy.Unknown);
    }

    public async Task<ProviderAuthenticationStatus> GetAuthenticationStatusAsync(
        ProviderConfig provider,
        CancellationToken cancellationToken)
    {
        if (accountService is null)
            throw new InvalidOperationException("Codex account capability is unavailable.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(provider.RequestTimeout);
        var account = await CodexFailureBoundary.InvokeAsync(
            () => accountService.ReadAccountAsync(timeout.Token),
            "Codex authentication status is unavailable.", cancellationToken);
        return new(
            account.IsAuthenticated(),
            account.Type,
            account.Email,
            account.PlanType);
    }

    public async Task<ProviderAuthenticationStatus> GetAuthenticationStatusAsync(
        CancellationToken cancellationToken)
    {
        if (accountService is null)
            throw new InvalidOperationException("Codex account capability is unavailable.");
        var account = await CodexFailureBoundary.InvokeAsync(
            () => accountService.ReadAccountAsync(cancellationToken),
            "Codex authentication status is unavailable.", cancellationToken);
        return new(account.IsAuthenticated(), account.Type, account.Email,
            account.PlanType);
    }

    public async Task<ProviderAuthenticationChallenge> StartAuthenticationAsync(
        CancellationToken cancellationToken)
    {
        if (accountService is null)
            throw new InvalidOperationException("Codex account capability is unavailable.");
        try
        {
            var login = await CodexFailureBoundary.InvokeAsync(
                () => accountService.StartDeviceCodeLoginAsync(cancellationToken),
                "Codex authentication is unavailable.", cancellationToken);
            return new(login.LoginId, login.VerificationUrl, login.UserCode, login.ExpiresAt);
        }
        catch (CodexLoginCapacityException exception)
        {
            throw new ProviderAuthenticationCapacityException(exception);
        }
    }

    public async Task<ProviderAuthenticationCompletion> PollAuthenticationAsync(
        string loginId,
        TimeSpan wait,
        CancellationToken cancellationToken)
    {
        if (accountService is null)
            throw new InvalidOperationException("Codex account capability is unavailable.");
        try
        {
            var completion = await CodexFailureBoundary.InvokeAsync(
                () => accountService.PollLoginCompletionAsync(
                    loginId, wait, cancellationToken),
                "Codex authentication is unavailable.", cancellationToken);
            return new(completion.State switch
            {
                CodexLoginCompletionState.Pending => ProviderAuthenticationCompletionState.Pending,
                CodexLoginCompletionState.Succeeded => ProviderAuthenticationCompletionState.Succeeded,
                CodexLoginCompletionState.Failed => ProviderAuthenticationCompletionState.Failed,
                CodexLoginCompletionState.Unavailable => ProviderAuthenticationCompletionState.Unavailable,
                CodexLoginCompletionState.Expired => ProviderAuthenticationCompletionState.Expired,
                CodexLoginCompletionState.Cancelled => ProviderAuthenticationCompletionState.Cancelled,
                _ => throw new InvalidOperationException("Unknown provider authentication state.")
            }, completion.ExpiresAt);
        }
        catch (CodexLoginNotFoundException exception)
        {
            throw new ProviderAuthenticationSessionNotFoundException(exception);
        }
    }

    public async Task<ProviderAuthenticationCompletion> CancelAuthenticationAsync(
        string loginId,
        CancellationToken cancellationToken)
    {
        if (accountService is null)
            throw new InvalidOperationException("Codex account capability is unavailable.");
        try
        {
            var completion = await CodexFailureBoundary.InvokeAsync(
                () => accountService.CancelLoginAsync(loginId, cancellationToken),
                "Codex authentication cancellation is unavailable.", cancellationToken);
            return new(completion.State switch
            {
                CodexLoginCompletionState.Succeeded => ProviderAuthenticationCompletionState.Succeeded,
                CodexLoginCompletionState.Failed => ProviderAuthenticationCompletionState.Failed,
                CodexLoginCompletionState.Expired => ProviderAuthenticationCompletionState.Expired,
                CodexLoginCompletionState.Cancelled => ProviderAuthenticationCompletionState.Cancelled,
                CodexLoginCompletionState.Unavailable => ProviderAuthenticationCompletionState.Unavailable,
                _ => throw new CodexAppServerProtocolException("Codex login cancellation did not reach a terminal state.")
            }, completion.ExpiresAt);
        }
        catch (CodexLoginNotFoundException exception)
        {
            throw new ProviderAuthenticationSessionNotFoundException(exception);
        }
    }

    public Task EraseAccountAsync(CancellationToken cancellationToken) =>
        accountService is null
            ? throw new InvalidOperationException("Codex account capability is unavailable.")
            : EraseCoreAsync(accountService, cancellationToken);

    private static async Task EraseCoreAsync(ICodexAccountService accounts, CancellationToken cancellationToken)
    {
        try { await accounts.EraseAccountAsync(cancellationToken); }
        catch (CodexLoginCapacityException exception) { throw new ProviderAuthenticationCapacityException(exception); }
        catch (CodexDiagnosticCapacityException exception) { throw new ProviderAuthenticationCapacityException(exception); }
    }

    public async Task<ProviderHealthStatus> GetHealthAsync(
        ProviderConfig provider,
        CancellationToken cancellationToken)
    {
        if (accountService is null)
            throw new InvalidOperationException("Codex account capability is unavailable.");
        var health = await CodexProviderHealthProbe.ProbeAsync(
            provider, accountService, cancellationToken);
        return new(health.State);
    }

    public async Task<string> GetContinuationScopeAsync(
        ProviderConfig provider,
        CancellationToken cancellationToken)
    {
        await using var authenticationUse = await authenticationScope.AcquireUseAsync(cancellationToken);
        if (accountService is null)
            throw new ProviderUnavailableException(
                "Codex native-continuation scope is unavailable.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(provider.RequestTimeout);
        var account = await CodexFailureBoundary.InvokeAsync(
            () => accountService.ReadAccountAsync(timeout.Token),
            "Codex native-continuation scope is unavailable.", cancellationToken);
        if (!account.IsAuthenticated())
            throw new ProviderUnavailableException("Codex authentication is required.");
        return BuildContinuationScope(account with { AuthenticationGeneration = authenticationUse.Generation });
    }

    private static string BuildContinuationScope(CodexAccountStatus account)
    {
        // Email alone cannot identify a workspace or a fresh sign-in. The owned
        // durable generation separates successful managed replacements while
        // preserving ordinary process restart; unresolved sign-ins admit no use.
        var email = string.IsNullOrWhiteSpace(account.Email)
            ? null
            : account.Email;
        var runtimeIdentity = email is null ? account.RuntimeIdentity : null;
        if (email is null && string.IsNullOrWhiteSpace(runtimeIdentity))
            throw new ProviderUnavailableException(
                "Codex native-continuation scope is unavailable.");
        var identity = JsonSerializer.SerializeToUtf8Bytes(new
        {
            ScopeVersion = 3,
            account.AuthenticationGeneration,
            account.Type,
            Email = email,
            account.UsesCodexManagedCredentials,
            RuntimeIdentity = runtimeIdentity
        });
        return Convert.ToHexString(SHA256.HashData(identity)).ToLowerInvariant();
    }

    public async Task<IReadOnlyList<ProviderModel>> ListModelsAsync(
        ProviderConfig provider,
        CancellationToken cancellationToken)
    {
        if (accountService is null)
            throw new InvalidOperationException("Codex model catalog capability is unavailable.");
        return await CodexFailureBoundary.InvokeAsync(
            () => ListVisibleTextModelsAsync(
                accountService, provider.RequestTimeout, cancellationToken),
            "Codex model catalog is unavailable.", cancellationToken);
    }

    internal static async Task<IReadOnlyList<ProviderModel>> ListVisibleTextModelsAsync(
        ICodexAccountService accountService,
        TimeSpan requestTimeout,
        CancellationToken cancellationToken,
        bool includeHidden = false,
        bool includeNonText = false)
    {
        const int maxModels = 1_000;
        const int maxPages = 32;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(requestTimeout);
        var models = new List<ProviderModel>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var cursors = new HashSet<string>(StringComparer.Ordinal);
        string? cursor = null;
        for (var page = 0; page < maxPages; page++)
        {
            var response = await accountService.ListModelsAsync(
                cursor, (uint)(maxModels - ids.Count), includeHidden, timeout.Token);
            if (response.Data is null)
                throw new CodexAppServerProtocolException("Codex app-server returned invalid model metadata.");
            foreach (var model in response.Data)
            {
                if (ids.Count >= maxModels || model is null
                    || string.IsNullOrWhiteSpace(model.Id)
                    || model.Id != model.Id.Trim()
                    || model.Id.Length > ProviderConfig.MaxModelLength
                    || !TextBounds.IsPersistable(model.Id)
                    || !ValidOptionalCatalogText(model.ModelName, ProviderConfig.MaxModelLength)
                    || !ValidOptionalCatalogText(model.DisplayName, 500)
                    || !ValidOptionalCatalogText(model.Description, 10_000)
                    || model.InputModalities is null
                    || model.InputModalities.Count > 32
                    || !ValidCatalogStrings(model.InputModalities, 100)
                    || model.SupportedReasoningEfforts is null
                    || model.SupportedReasoningEfforts.Count > 32
                    || model.SupportedReasoningEfforts.Any(option => option is null)
                    || !ValidCatalogStrings(
                        model.SupportedReasoningEfforts.Select(option => option.ReasoningEffort), 100)
                    || !ValidOptionalCatalogText(model.DefaultReasoningEffort, 100)
                    || !ids.Add(model.Id))
                    throw new CodexAppServerProtocolException(
                        "Codex app-server model catalog exceeded its limit or contained invalid or duplicate models.");
                if ((includeHidden || !model.Hidden)
                    && (includeNonText || model.InputModalities.Contains("text", StringComparer.Ordinal)))
                {
                    if (model.IsDefault && models.Any(item => item.IsDefault == true))
                        throw new CodexAppServerProtocolException(
                            "Codex app-server model catalog contained multiple default models.");
                    // Native defaults and selectable efforts are independent (pinned
                    // openai_models.rs:790-803). The shared UI default describes a
                    // selectable choice; null selection restores the native policy.
                    var selectableDefault = model.SupportedReasoningEfforts.Any(option =>
                        string.Equals(option.ReasoningEffort, model.DefaultReasoningEffort,
                            StringComparison.Ordinal)) ? model.DefaultReasoningEffort : null;
                    models.Add(new ProviderModel(
                        model.Id,
                        Name: model.ModelName,
                        DisplayName: model.DisplayName,
                        Description: model.Description,
                        InputModalities: model.InputModalities.ToArray(),
                        SupportedReasoningEfforts: model.SupportedReasoningEfforts
                            .Select(option => option.ReasoningEffort).ToArray(),
                        DefaultReasoningEffort: selectableDefault,
                        IsDefault: model.IsDefault));
                }
            }
            if (response.NextCursor is null)
                return models;
            if (string.IsNullOrWhiteSpace(response.NextCursor)
                || response.NextCursor != response.NextCursor.Trim()
                || response.NextCursor.Length > 1_024
                || ids.Count >= maxModels || !cursors.Add(response.NextCursor))
                throw new CodexAppServerProtocolException(
                    "Codex app-server returned invalid model pagination.");
            cursor = response.NextCursor;
        }
        throw new CodexAppServerProtocolException(
            "Codex app-server model catalog exceeded its page limit.");
    }

    private static bool ValidOptionalCatalogText(string? value, int maximum) =>
        value is null || TextBounds.IsPersistable(value)
            && value.Length is > 0 && value.Length <= maximum
            && value == value.Trim();

    private static bool ValidCatalogStrings(IEnumerable<string?> values, int maximum)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        return values.All(value => value is not null
            && TextBounds.IsPersistable(value)
            && value.Length is > 0 && value.Length <= maximum
            && value == value.Trim() && seen.Add(value));
    }

    public Task<HarnessTurnResult> ExecuteTurnAsync(
        ProviderConfig provider,
        HarnessTurnRequest request,
        CancellationToken cancellationToken) => CodexFailureBoundary.InvokeAsync(
        () => ExecuteTurnCoreAsync(provider, request, cancellationToken),
        "Codex chat is unavailable.", cancellationToken);

    private async Task<HarnessTurnResult> ExecuteTurnCoreAsync(
        ProviderConfig provider,
        HarnessTurnRequest request,
        CancellationToken cancellationToken)
    {
        ValidateRequest(provider, request);
        await using var authenticationUse = await authenticationScope.AcquireUseAsync(cancellationToken);
        if (request.ContinuationScope is not null)
        {
            if (accountService is null)
                throw new ProviderUnavailableException("Codex continuation authentication scope is unavailable.");
            var account = await accountService.ReadAccountAsync(cancellationToken);
            if (!account.IsAuthenticated()
                || !string.Equals(request.ContinuationScope,
                    BuildContinuationScope(account with { AuthenticationGeneration = authenticationUse.Generation }), StringComparison.Ordinal))
                throw new ProviderUnavailableException("Codex authentication changed after continuation selection; retry with the current account.");
        }
        var input = CodexMessageTranslator.Translate(
            request.Messages,
            resumedThread: request.ContinuationId is not null,
            contextCheckpointResume: request.ContextCheckpointResume);
        var tools = request.Tools?.Select(tool => new CodexAppServerProtocol.DynamicToolSpec(
            "function", tool.Name, tool.Description, tool.InputSchema)).ToArray();
        var execution = new CodexAppServerExecution(
                UserText: input.UserText,
                ThreadId: request.ContinuationId,
                Cwd: request.WorkingDirectory,
                Model: request.SelectedModel,
                DynamicTools: tools,
                ReasoningEffort: request.ReasoningEffort,
                DeveloperInstructions: input.DeveloperInstructions,
                HistoryItems: input.HistoryItems,
                SubagentActivityCallback: request.SubagentActivityCallback,
                Steering: request.Steering,
                OutputCompletedCallback: request.OutputCompletedCallback is null
                    ? null
                    : (output, token) => request.OutputCompletedCallback(
                        output.Select(item => new HarnessOutputItem(item.Reasoning, item.Text)).ToArray(),
                        token),
                ToolCompositionCallback: request.ToolCompositionCallback,
                UsageUpdatedCallback: request.UsageUpdatedCallback,
                GoalGuidance: request.GoalGuidance);

        async Task<CodexAppServerProtocol.DynamicToolCallResponse> HandleLegacyAsync(
            CodexAppServerProtocol.DynamicToolCallParams call,
            CancellationToken token)
        {
            if (request.ToolCallStartedCallback is not null)
                await request.ToolCallStartedCallback(
                    new HarnessToolCallStart(call.CallId, call.Tool));
            var toolResult = await request.ToolCallback!(
                new HarnessToolCall(call.CallId, call.Tool, call.Arguments.GetRawText())
                { OversizedArgumentBytes = call.OversizedArgumentBytes },
                token);
            if (toolResult is null)
                throw new InvalidOperationException("Provider tool callback returned no result.");
            return new(
                CodexAppServerProtocol.DynamicToolCallOutputContentItem.FromResult(toolResult),
                toolResult.Success,
                toolResult.ContextCheckpointRequested);
        }

        async Task<CodexAppServerProtocol.DynamicToolCallResponse> HandleOrderedAsync(
            CodexAppServerProtocol.DynamicToolCallParams call,
            IReadOnlyList<CodexAppServerOutputItem> precedingOutput,
            CancellationToken token)
        {
            if (request.ToolCallStartedCallback is not null)
                await request.ToolCallStartedCallback(
                    new HarnessToolCallStart(call.CallId, call.Tool));
            var toolResult = await request.OrderedToolCallback!(
                new HarnessToolInvocation(
                    new HarnessToolCall(call.CallId, call.Tool, call.Arguments.GetRawText())
                    { OversizedArgumentBytes = call.OversizedArgumentBytes },
                    precedingOutput.Select(item =>
                        new HarnessOutputItem(item.Reasoning, item.Text)).ToArray()),
                token);
            if (toolResult is null)
                throw new InvalidOperationException("Provider ordered-tool callback returned no result.");
            return new(
                CodexAppServerProtocol.DynamicToolCallOutputContentItem.FromResult(toolResult),
                toolResult.Success,
                toolResult.ContextCheckpointRequested);
        }

        CodexAppServerResult result;
        if (request.OrderedToolCallback is not null
            && runtime is ICodexOrderedAppServerRuntime orderedRuntime)
        {
            result = await orderedRuntime.ExecuteOrderedAsync(
                settings.LaunchOptions(), ClientInfo, execution, HandleOrderedAsync,
                provider.RequestTimeout, request.ContentDeltaCallback,
                request.ReasoningDeltaCallback, cancellationToken);
        }
        else
        {
            result = await runtime.ExecuteAsync(
                settings.LaunchOptions(), ClientInfo, execution,
                request.OrderedToolCallback is not null
                    ? async (call, token) => await HandleOrderedAsync(call, [], token)
                    : request.ToolCallback is null ? null : HandleLegacyAsync,
                provider.RequestTimeout, request.ContentDeltaCallback,
                request.ReasoningDeltaCallback, cancellationToken);
        }

        return new(
            result.ThreadId,
            result.TurnId,
            result.AssistantText,
            result.ReasoningText,
            [],
            result.Usage ?? new HarnessTurnUsage(null, null, null),
            result.Status == "completed"
                ? HarnessFinishReason.Completed
                : throw new CodexAppServerProtocolException(
                    $"Codex returned unsupported terminal status '{result.Status}'."),
            result.OrderedOutput?.Select(item =>
                new HarnessOutputItem(item.Reasoning, item.Text)).ToArray(),
            ContextCheckpoint: result.ContextCheckpoint);
    }

    private static void ValidateRequest(ProviderConfig provider, HarnessTurnRequest request)
    {
        ProviderTurnRequestContract.ValidateCore(provider, request, ProviderTypes.Codex);
        if (request.Tools is { Count: > 0 }
            && request.ToolCallback is null
            && request.OrderedToolCallback is null)
            throw new ArgumentException("A tool callback is required when Codex dynamic tools are declared.", nameof(request));
        if (request.ToolChoice == HarnessToolChoice.Required)
            throw new UnsupportedProviderCapabilityException(
                ProviderTypes.Codex, nameof(ProviderCapabilities.RequiredToolChoice));
        if (!Enum.IsDefined(request.PromptCaching))
            throw new ArgumentOutOfRangeException(nameof(request),
                "Prompt-caching intent is invalid.");
    }
}

internal sealed record CodexMessageProjection(
    string UserText,
    string? DeveloperInstructions,
    IReadOnlyList<JsonElement> HistoryItems);

internal static class CodexMessageTranslator
{
    internal const string ContextCheckpointResumeInput =
        "Harness reached a context-maintenance boundary. Continue the authorized task from the recorded "
        + "tool outcome and history; a deferred or no-op result is not a completed compaction. "
        + "Do not repeat completed tools or unchanged compaction requests.";

    internal static CodexMessageProjection Translate(
        IReadOnlyList<HarnessMessage> messages,
        bool resumedThread,
        bool contextCheckpointResume = false)
    {
        ArgumentNullException.ThrowIfNull(messages);
        if (messages.Any(message => message.Audio is not null))
            throw new UnsupportedProviderCapabilityException(ProviderTypes.Codex, "AudioInput");
        HarnessTranscript.Validate(messages);
        // Native guidance is always user-role input, never forged assistant or
        // developer authority. Merge beside the actual live user copy where possible.
        messages = GoalGuidance.ForProvider(SkillContextProjection.ForProvider(messages))
            .Select(message => message.Kind == HarnessMessageKind.GoalGuidance
                ? HarnessMessage.User(message.Content!) : message).ToArray();
        if (contextCheckpointResume && resumedThread)
            throw new InvalidOperationException(
                "A context checkpoint must rebuild a new Codex thread from canonical history.");
        if (messages.Count == 0
            || (!contextCheckpointResume && messages[^1].Kind != HarnessMessageKind.User))
            throw new InvalidOperationException(
                "A Codex turn must end with exactly one live Harness user message.");

        if (resumedThread)
        {
            if (messages.Count != 1)
                throw new InvalidOperationException(
                    "A resumed Codex thread accepts only the new Harness user message.");
            return new(messages[0].Content!, null, []);
        }

        var historyStart = 0;
        string? developerInstructions = null;
        if (messages[0].Kind == HarnessMessageKind.Instruction)
        {
            developerInstructions = messages[0].Content;
            historyStart = 1;
        }

        var historyItems = new List<JsonElement>();
        var historyEnd = contextCheckpointResume ? messages.Count : messages.Count - 1;
        for (var index = historyStart; index < historyEnd; index++)
        {
            var message = messages[index];
            switch (message.Kind)
            {
                case HarnessMessageKind.Instruction:
                    throw new InvalidOperationException(
                        "Codex history cannot contain an instruction after conversation history begins.");
                case HarnessMessageKind.User:
                    historyItems.Add(TextMessage("user", "input_text", message.Content!));
                    break;
                case HarnessMessageKind.Assistant:
                    if (message.Content is not null)
                        historyItems.Add(TextMessage("assistant", "output_text", message.Content));
                    historyItems.AddRange(message.ToolCalls.Select(FunctionCall));
                    break;
                case HarnessMessageKind.ToolResult:
                    historyItems.Add(JsonSerializer.SerializeToElement(new
                    {
                        type = "function_call_output",
                        call_id = message.ToolCallId,
                        output = message.Content
                    }));
                    break;
                default:
                    throw new InvalidOperationException(
                        $"Unsupported Harness message kind '{message.Kind}'.");
            }
        }

        return new(contextCheckpointResume ? ContextCheckpointResumeInput : messages[^1].Content!,
            developerInstructions, historyItems);
    }

    private static JsonElement TextMessage(string role, string contentType, string text) =>
        JsonSerializer.SerializeToElement(new
        {
            type = "message",
            role,
            content = new[] { new { type = contentType, text } }
        });

    private static JsonElement FunctionCall(HarnessToolCall call) =>
        JsonSerializer.SerializeToElement(new
        {
            type = "function_call",
            call_id = call.CallId,
            name = call.Name,
            arguments = call.ArgumentsJson
        });
}
