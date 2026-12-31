using System.Text;
using System.Text.Json;
using System.Threading.Channels;

internal sealed record CodexAppServerExecution(
    string UserText,
    string? ThreadId = null,
    string? Cwd = null,
    string? Model = null,
    string? ModelProvider = null,
    IReadOnlyList<CodexAppServerProtocol.DynamicToolSpec>? DynamicTools = null,
    string? ReasoningEffort = null,
    string? DeveloperInstructions = null,
    IReadOnlyList<JsonElement>? HistoryItems = null,
    Func<HarnessSubagentActivity, ValueTask>? SubagentActivityCallback = null,
    IRunSteeringSource? Steering = null,
    Func<IReadOnlyList<CodexAppServerOutputItem>, CancellationToken, Task>? OutputCompletedCallback = null,
    Action<HarnessTurnUsage>? UsageUpdatedCallback = null,
    GuidanceTransport? Guidance = null,
    // The turn goes into a new thread that has ThreadId's turns up to this one; ThreadId itself stays as it is.
    string? ForkAfterTurnId = null);

internal sealed record CodexAppServerOutputItem(
    bool Reasoning,
    string Text,
    string? ItemId = null);

internal sealed class CodexAppServerPartialFailureException(
    Exception innerException,
    HarnessPartialTurn partialTurn) : Exception(innerException.Message, innerException),
    IHarnessProviderStreamFailure
{
    public HarnessPartialTurn PartialTurn { get; } = partialTurn;
}

internal sealed class CodexAppServerPartialProtocolException(
    CodexAppServerProtocolException innerException,
    HarnessPartialTurn partialTurn) : CodexAppServerProtocolException(
        innerException.Message, innerException),
    IHarnessProviderStreamFailure
{
    public HarnessPartialTurn PartialTurn { get; } = partialTurn;
}

internal sealed class CodexAppServerPartialCancellationException(
    OperationCanceledException innerException,
    HarnessPartialTurn partialTurn) : OperationCanceledException(
        innerException.Message, innerException, innerException.CancellationToken),
    IHarnessProviderStreamFailure,
    IHarnessProviderStreamCancellation
{
    public HarnessPartialTurn PartialTurn { get; } = partialTurn;
}

internal sealed class CodexAppServerPartialTimeoutException(
    HarnessPartialTurn partialTurn) : TimeoutException(
        "Codex app-server did not make progress within its configured timeout."),
    IHarnessProviderStreamFailure
{
    public HarnessPartialTurn PartialTurn { get; } = partialTurn;
}

internal sealed record CodexAppServerResult(
    string ThreadId,
    string TurnId,
    string Status,
    string AssistantText,
    string ReasoningText,
    IReadOnlyList<CodexAppServerOutputItem>? OrderedOutput = null,
    HarnessTurnUsage? Usage = null,
    bool ContextCheckpoint = false);

internal interface ICodexAppServerRuntime
{
    Task<CodexAppServerResult> ExecuteAsync(
        CodexAppServerLaunchOptions launchOptions,
        CodexAppServerProtocol.ClientInfo clientInfo,
        CodexAppServerExecution execution,
        Func<CodexAppServerProtocol.DynamicToolCallParams, CancellationToken,
            Task<CodexAppServerProtocol.DynamicToolCallResponse>>? dynamicToolHandler = null,
        TimeSpan? timeout = null,
        Func<string, ValueTask>? onContentDelta = null,
        Func<string, ValueTask>? onReasoningDelta = null,
        CancellationToken cancellationToken = default);
}

internal interface ICodexOrderedAppServerRuntime : ICodexAppServerRuntime
{
    Task<CodexAppServerResult> ExecuteOrderedAsync(
        CodexAppServerLaunchOptions launchOptions,
        CodexAppServerProtocol.ClientInfo clientInfo,
        CodexAppServerExecution execution,
        Func<CodexAppServerProtocol.DynamicToolCallParams,
            IReadOnlyList<CodexAppServerOutputItem>, CancellationToken,
            Task<CodexAppServerProtocol.DynamicToolCallResponse>>? orderedDynamicToolHandler = null,
        TimeSpan? timeout = null,
        Func<string, ValueTask>? onContentDelta = null,
        Func<string, ValueTask>? onReasoningDelta = null,
        CancellationToken cancellationToken = default);
}

internal sealed class CodexAppServerRuntime(
    CodexAppServerConnectionHost connectionHost) : ICodexOrderedAppServerRuntime, IAsyncDisposable
{
    internal CodexAppServerRuntime(CodexAppServerClient client)
        : this(new CodexAppServerConnectionHost(client)) { }

    internal static readonly TimeSpan DefaultExecutionTimeout = TimeSpan.FromMinutes(5);
    internal const int MaxComposingToolItems = 128;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        MaxDepth = 64,
        PropertyNameCaseInsensitive = false,
        NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.Strict
    };
    private static readonly IReadOnlyDictionary<string, JsonElement> IsolatedThreadConfig =
        new Dictionary<string, JsonElement>(StringComparer.Ordinal)
        {
            ["agents.enabled"] = JsonSerializer.SerializeToElement(false),
            ["features.apps"] = JsonSerializer.SerializeToElement(false),
            ["features.browser_use"] = JsonSerializer.SerializeToElement(false),
            ["features.browser_use_external"] = JsonSerializer.SerializeToElement(false),
            ["features.browser_use_full_cdp_access"] = JsonSerializer.SerializeToElement(false),
            ["features.computer_use"] = JsonSerializer.SerializeToElement(false),
            ["features.default_mode_request_user_input"] = JsonSerializer.SerializeToElement(false),
            ["features.deferred_executor"] = JsonSerializer.SerializeToElement(false),
            ["features.goals"] = JsonSerializer.SerializeToElement(false),
            ["features.image_generation"] = JsonSerializer.SerializeToElement(false),
            ["features.in_app_browser"] = JsonSerializer.SerializeToElement(false),
            ["features.multi_agent_v2"] = JsonSerializer.SerializeToElement(false),
            ["features.plugins"] = JsonSerializer.SerializeToElement(false),
            ["features.remote_plugin"] = JsonSerializer.SerializeToElement(false),
            // Since 0.164.0 the native permission-request tool is gated only by this
            // feature, not by an available environment. Override a persisted opt-in.
            ["features.request_permissions_tool"] = JsonSerializer.SerializeToElement(false),
            ["features.shell_tool"] = JsonSerializer.SerializeToElement(false),
            ["features.standalone_web_search"] = JsonSerializer.SerializeToElement(false),
            ["features.tool_suggest"] = JsonSerializer.SerializeToElement(false),
            ["features.unified_exec"] = JsonSerializer.SerializeToElement(false),
            ["features.view_image"] = JsonSerializer.SerializeToElement(false),
            ["tools.experimental_request_user_input.enabled"] = JsonSerializer.SerializeToElement(false),
            ["tools.update_plan.enabled"] = JsonSerializer.SerializeToElement(false),
            ["web_search"] = JsonSerializer.SerializeToElement("disabled"),
            // Harness delivers the workspace's project instructions itself (ProjectInstructions),
            // with cache-aware updates; Codex's own cwd AGENTS.md discovery would duplicate them.
            ["project_doc_max_bytes"] = JsonSerializer.SerializeToElement(0)
        };
    private static readonly IReadOnlyList<JsonElement> NoEnvironments = Array.Empty<JsonElement>();

    private static async Task<string> ResolveDefaultReasoningEffortAsync(
        CodexAppServerConnection connection, string? cwd, string selectedModel,
        TimeSpan timeout, CancellationToken cancellationToken)
    {
        const int maxModels = 1_000;
        const int maxPages = 32;
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        try
        {
            var policy = await connection.RequestAsync<CodexAppServerProtocol.ConfigReadResponse>(
                CodexAppServerProtocol.ConfigReadMethod,
                new CodexAppServerProtocol.ConfigReadParams(cwd, IncludeLayers: false),
                timeout, deadline.Token);
            if (policy.Config is null)
                throw new CodexAppServerProtocolException("Codex app-server returned invalid default reasoning policy.");
            if (policy.Config.ModelReasoningEffort is { } configured)
                return RequireBoundedId(configured, "configured reasoning effort", 100);

            selectedModel = RequireBoundedId(selectedModel, "model", ProviderConfig.MaxModelLength);
            var ids = new HashSet<string>(StringComparer.Ordinal);
            var cursors = new HashSet<string>(StringComparer.Ordinal);
            string? cursor = null;
            string? modelDefault = null;
            for (var page = 0; page < maxPages; page++)
            {
                var catalog = await connection.RequestAsync<CodexAppServerProtocol.ModelListResponse>(
                    CodexAppServerProtocol.ModelListMethod,
                    new CodexAppServerProtocol.ModelListParams(cursor, (uint)(maxModels - ids.Count), IncludeHidden: true),
                    timeout, deadline.Token);
                if (catalog.Data is null)
                    throw new CodexAppServerProtocolException("Codex app-server returned invalid model metadata.");
                foreach (var model in catalog.Data)
                {
                    if (ids.Count >= maxModels || model is null
                        || !ValidDefaultMetadataText(model.Id, ProviderConfig.MaxModelLength)
                        || !ValidDefaultMetadataText(model.ModelName, ProviderConfig.MaxModelLength)
                        || !ids.Add(model.Id)
                        || !ValidDefaultMetadataText(model.DefaultReasoningEffort, 100)
                        || model.SupportedReasoningEfforts is null
                        || model.SupportedReasoningEfforts.Count > 32
                        || model.SupportedReasoningEfforts.Any(option => option is null
                            || !ValidDefaultMetadataText(option.ReasoningEffort, 100))
                        || model.SupportedReasoningEfforts.Select(option => option.ReasoningEffort)
                            .Distinct(StringComparer.Ordinal).Count() != model.SupportedReasoningEfforts.Count)
                        throw new CodexAppServerProtocolException(
                            "Codex app-server returned invalid or duplicate model reasoning metadata.");
                    if (string.Equals(model.Id, selectedModel, StringComparison.Ordinal)
                        || string.Equals(model.ModelName, selectedModel, StringComparison.Ordinal))
                    {
                        if (modelDefault is not null)
                            throw new CodexAppServerProtocolException(
                                "Codex app-server returned ambiguous selected-model reasoning metadata.");
                        modelDefault = model.DefaultReasoningEffort;
                    }
                }
                if (catalog.NextCursor is null)
                    return modelDefault ?? throw new UnsupportedProviderCapabilityException(
                        ProviderTypes.Codex, "selected-model default reasoning effort");
                if (ids.Count >= maxModels || !ValidDefaultMetadataText(catalog.NextCursor, 1_024)
                    || !cursors.Add(catalog.NextCursor))
                    throw new CodexAppServerProtocolException("Codex app-server returned invalid model pagination.");
                cursor = catalog.NextCursor;
            }
            throw new CodexAppServerProtocolException("Codex app-server model catalog exceeded its page limit.");
        }
        catch (OperationCanceledException exception) when (
            !cancellationToken.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            throw new TimeoutException("Codex default reasoning discovery exceeded its configured timeout.", exception);
        }
        // Each request's timeout starts after the discovery deadline, so it cannot expire first; but a starved thread
        // pool can run its timer callback before the deadline's. Once the discovery budget has elapsed, the
        // discovery deadline is what expired, whichever callback ran first.
        catch (TimeoutException exception) when (
            !cancellationToken.IsCancellationRequested
            && DiscoveryBudgetElapsed(System.Diagnostics.Stopwatch.GetElapsedTime(started), timeout))
        {
            throw new TimeoutException("Codex default reasoning discovery exceeded its configured timeout.", exception);
        }
    }

    // Timers count whole ticks of a coarse clock (Environment.TickCount64: 1 ms on Linux, about 15.6 ms on Windows),
    // not Stopwatch, so a request timer can fire up to one tick before the Stopwatch shows the same span: most
    // likely for the first request, which starts microseconds after the discovery's start. A request timeout within
    // one tick of the discovery budget therefore ends that budget too.
    internal static readonly TimeSpan DiscoveryTimerTolerance = TimeSpan.FromMilliseconds(16);

    internal static bool DiscoveryBudgetElapsed(TimeSpan elapsed, TimeSpan budget) =>
        elapsed >= budget - DiscoveryTimerTolerance;

    private static bool ValidDefaultMetadataText(string? text, int maximum) =>
        !string.IsNullOrWhiteSpace(text) && text.Length <= maximum
        && text == text.Trim() && TextBounds.IsPersistable(text);

    public async Task<CodexAppServerResult> ExecuteAsync(
        CodexAppServerLaunchOptions launchOptions,
        CodexAppServerProtocol.ClientInfo clientInfo,
        CodexAppServerExecution execution,
        Func<CodexAppServerProtocol.DynamicToolCallParams, CancellationToken,
            Task<CodexAppServerProtocol.DynamicToolCallResponse>>? dynamicToolHandler = null,
        TimeSpan? timeout = null,
        Func<string, ValueTask>? onContentDelta = null,
        Func<string, ValueTask>? onReasoningDelta = null,
        CancellationToken cancellationToken = default) =>
        await ExecuteOrderedAsync(
            launchOptions, clientInfo, execution,
            dynamicToolHandler is null
                ? null
                : (call, _, token) => dynamicToolHandler(call, token),
            timeout,
            onContentDelta, onReasoningDelta, cancellationToken);

    public async Task<CodexAppServerResult> ExecuteOrderedAsync(
        CodexAppServerLaunchOptions launchOptions,
        CodexAppServerProtocol.ClientInfo clientInfo,
        CodexAppServerExecution execution,
        Func<CodexAppServerProtocol.DynamicToolCallParams,
            IReadOnlyList<CodexAppServerOutputItem>, CancellationToken,
            Task<CodexAppServerProtocol.DynamicToolCallResponse>>? orderedDynamicToolHandler = null,
        TimeSpan? timeout = null,
        Func<string, ValueTask>? onContentDelta = null,
        Func<string, ValueTask>? onReasoningDelta = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(execution);
        if (string.IsNullOrWhiteSpace(execution.UserText))
            throw new ArgumentException("Codex app-server user input is required.", nameof(execution));
        var executionTimeout = timeout ?? DefaultExecutionTimeout;
        if (executionTimeout <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(timeout));
        CodexAppServerConnectionLease? lease = null;
        CodexAppServerConnection? connection = null;
        string? threadId = null;
        string? turnId = null;
        var checkpointRequested = false;
        var checkpointCompleted = false;
        // Something was sent that adds to the saved thread, or this conversation had none.
        var threadChanged = execution.ThreadId is null || execution.ForkAfterTurnId is not null;
        try
        {
            lease = await connectionHost.AcquireAsync(
                launchOptions, clientInfo, executionTimeout,
                requireAuthentication: true,
                cancellationToken: cancellationToken);
            connection = lease.Connection;

            string nativeModel;
            string nativeCwd;
            if (execution.ThreadId is null)
            {
                var started = await connection.RequestAsync<CodexAppServerProtocol.ThreadStartResponse>(
                    CodexAppServerProtocol.ThreadStartMethod,
                    new CodexAppServerProtocol.ThreadStartParams(
                        Cwd: execution.Cwd,
                        Model: execution.Model,
                        ModelProvider: execution.ModelProvider,
                        DynamicTools: execution.DynamicTools,
                        DeveloperInstructions: execution.DeveloperInstructions,
                        Config: IsolatedThreadConfig,
                        Environments: NoEnvironments,
                        Ephemeral: false), executionTimeout, cancellationToken);
                threadId = RequireId(started.Thread?.Id, "thread");
                nativeModel = RequireBoundedId(started.Model, "model", ProviderConfig.MaxModelLength);
                nativeCwd = RequireNativeCwd(started.Cwd);
            }
            else
            {
                var requestedThread = RequireId(execution.ThreadId, "thread");
                CodexAppServerProtocol.ThreadResumeResponse resumed;
                try
                {
                    if (execution.ForkAfterTurnId is { } lastTurn)
                        resumed = await connection.RequestAsync<CodexAppServerProtocol.ThreadResumeResponse>(
                            CodexAppServerProtocol.ThreadForkMethod,
                            new CodexAppServerProtocol.ThreadForkParams(requestedThread, lastTurn, execution.Cwd, execution.Model,
                                execution.ModelProvider, IsolatedThreadConfig, ExcludeTurns: true), executionTimeout, cancellationToken);
                    else resumed = await connection.RequestAsync<CodexAppServerProtocol.ThreadResumeResponse>(
                        CodexAppServerProtocol.ThreadResumeMethod,
                        new CodexAppServerProtocol.ThreadResumeParams(
                            ThreadId: requestedThread,
                            Cwd: execution.Cwd,
                            Model: execution.Model,
                            ModelProvider: execution.ModelProvider,
                            Config: IsolatedThreadConfig,
                            // Codex restores its own history even when the response
                            // is metadata-only. Harness has no use for the echoed turns.
                            ExcludeTurns: true), executionTimeout, cancellationToken);
                }
                catch (CodexAppServerRemoteException failure) when (failure.Code == -32600
                    && (string.Equals(failure.ExactMessage, $"no rollout found for thread id {requestedThread}", StringComparison.Ordinal)
                        // A fork: the thread no longer has that turn as one of its own.
                        || execution.ForkAfterTurnId is { } missing
                            && (failure.ExactMessage == $"turn not found: {missing}"
                                || failure.ExactMessage?.StartsWith($"lastTurnId '{missing}' ", StringComparison.Ordinal) == true)))
                {
                    // The pinned app-server refuses this resume or fork before a turn or tool callback can start.
                    cancellationToken.ThrowIfCancellationRequested();
                    throw new CodexContinuationMissingException(failure);
                }
                threadId = execution.ForkAfterTurnId is null
                    ? RequireMatchingId(resumed.Thread?.Id, execution.ThreadId, "resumed thread") : RequireId(resumed.Thread?.Id, "forked thread");
                if (execution.ForkAfterTurnId is not null && threadId == requestedThread)
                    throw new CodexAppServerProtocolException("Codex app-server thread/fork returned the thread it was to fork.");
                nativeModel = RequireBoundedId(resumed.Model, "model", ProviderConfig.MaxModelLength);
                nativeCwd = RequireNativeCwd(resumed.Cwd);
            }

            // Native null effort keeps the previous thread override. Resolve
            // current provider policy instead of sending an ambiguous omission.
            var reasoningEffort = execution.ReasoningEffort
                ?? await ResolveDefaultReasoningEffortAsync(connection,
                    execution.Cwd ?? nativeCwd, execution.Model ?? nativeModel, executionTimeout, cancellationToken);

            if (execution.HistoryItems is { Count: > 0 } historyItems)
            {
                threadChanged = true;
                await connection.RequestAsync<CodexAppServerProtocol.ThreadInjectItemsResponse>(
                    CodexAppServerProtocol.ThreadInjectItemsMethod,
                    new CodexAppServerProtocol.ThreadInjectItemsParams(threadId, historyItems),
                    executionTimeout,
                    cancellationToken);
            }

            using var notifications = connection.CollectProtocolNotifications(threadId);
            threadChanged = true;
            var turnResponse = await connection.RequestAsync<CodexAppServerProtocol.TurnStartResponse>(
                CodexAppServerProtocol.TurnStartMethod,
                new CodexAppServerProtocol.TurnStartParams(
                    threadId, [CodexAppServerProtocol.TextUserInput.FromText(execution.UserText)],
                    execution.Cwd, execution.Model, reasoningEffort,
                    Environments: NoEnvironments), executionTimeout, cancellationToken);
            var startedTurn = turnResponse.Turn
                ?? throw new CodexAppServerProtocolException("Codex app-server turn/start omitted a turn.");
            turnId = RequireId(startedTurn.Id, "turn");
            if (!string.Equals(startedTurn.Status, "inProgress", StringComparison.Ordinal))
                throw new CodexAppServerProtocolException("Codex app-server turn/start returned a non-running turn.");

            if (execution.Guidance is { } guidance)
                await guidance.Started(threadId, cancellationToken);
            using var additiveInputGate = new SemaphoreSlim(1, 1);
            using var steeringLifetime = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken);
            Exception? steeringFailure = null;
            var steeringUncertain = false;
            var steeringTask = execution.Steering is null
                ? Task.CompletedTask
                : PumpSteeringAsync(
                    connection, execution.Steering, threadId, turnId,
                    executionTimeout, steeringLifetime.Token, additiveInputGate,
                    () => Volatile.Write(ref steeringUncertain, true)).ContinueWith(task =>
                    {
                        if (task.Exception is { } failure)
                        {
                            steeringFailure = failure.GetBaseException();
                            // Do not let the obsolete, unsteered provider turn
                            // continue consuming tools/tokens until it happens
                            // to finish. Collect observes this linked cancellation.
                            steeringLifetime.Cancel();
                        }
                    }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            CodexAppServerResult result;
            Exception? collectionFailure = null;
            try
            {
                result = await CollectAsync(
                    connection, notifications, threadId, turnId,
                    orderedDynamicToolHandler, onContentDelta, onReasoningDelta,
                    execution.SubagentActivityCallback,
                    execution.OutputCompletedCallback,
                    execution.UsageUpdatedCallback,
                    executionTimeout, steeringLifetime.Token,
                    onContextCheckpoint: () => checkpointRequested = true,
                    guidance: execution.Guidance, steering: execution.Steering,
                    additiveInputGate: additiveInputGate,
                    stopped: cancellationToken,
                    steeringSettled: async token =>
                    {
                        await steeringTask.WaitAsync(token);
                        return !Volatile.Read(ref steeringUncertain);
                    });
            }
            catch (OperationCanceledException) when (steeringFailure is not null)
            {
                await TryInterruptAsync(connection, threadId, turnId);
                collectionFailure = new CodexAppServerProtocolException(
                    "Codex app-server could not apply an in-flight steering update.",
                    steeringFailure);
                throw collectionFailure;
            }
            catch (Exception exception) { collectionFailure = exception; throw; }
            finally
            {
                await OwnedTaskSettlement.CancelAndJoinAsync(
                    steeringLifetime, [steeringTask], collectionFailure);
            }
            if (steeringFailure is not null)
            {
                await TryInterruptAsync(connection, threadId, turnId);
                throw new CodexAppServerProtocolException(
                    "Codex app-server could not apply an in-flight steering update.",
                    steeringFailure);
            }
            checkpointCompleted = result.ContextCheckpoint;
            return result;
        }
        catch (TimeoutException)
        {
            await TryInterruptAsync(connection, threadId, turnId);
            throw;
        }
        catch (OperationCanceledException exception) when (cancellationToken.IsCancellationRequested)
        {
            if (exception is IHarnessProviderStreamFailure { PartialTurn.Kept: not null }) throw;
            if (!threadChanged)
                throw new CodexAppServerPartialCancellationException(exception,
                    new(null, null, new(execution.ThreadId!, null, 0)));
            await TryInterruptAsync(connection, threadId, turnId);
            throw;
        }
        catch (CodexAppServerProtocolException)
        {
            // This invocation is no longer consuming native traffic. Reuse the
            // existing bounded interrupt route; its acknowledgement is not proof
            // of settlement and does not authorize killing unrelated shared turns.
            await TryInterruptAsync(connection, threadId, turnId);
            throw;
        }
        catch (Exception)
        {
            // Subscriber or joined-cleanup failures also stop consumption of
            // this native turn. Interrupt only its identity; never kill another
            // active lease, and retain the original failure/partial output.
            await TryInterruptAsync(connection, threadId, turnId);
            throw;
        }
        finally
        {
            if (lease is not null)
            {
                // A failed checkpoint did not establish that the turn stopped. Retire
                // this connection after its other active leases finish, without killing
                // unrelated conversations that currently share the app-server process.
                if (checkpointRequested && !checkpointCompleted) lease.Invalidate();
                await lease.DisposeAsync();
            }
        }
    }

    public ValueTask DisposeAsync() => connectionHost.DisposeAsync();

    private static async Task PumpSteeringAsync(
        CodexAppServerConnection connection,
        IRunSteeringSource steering,
        string threadId,
        string turnId,
        TimeSpan timeout,
        CancellationToken cancellationToken,
        SemaphoreSlim additiveInputGate,
        Action uncertain)
    {
        RunSteeringInstruction? current = null;
        var sending = false;
        try
        {
            await foreach (var instruction in steering.ReadAllAsync(cancellationToken))
            {
                current = instruction;
                await additiveInputGate.WaitAsync(cancellationToken);
                try
                {
                    sending = true;
                    var response = await connection.RequestAsync<
                        CodexAppServerProtocol.TurnSteerResponse>(
                        CodexAppServerProtocol.TurnSteerMethod,
                        new CodexAppServerProtocol.TurnSteerParams(
                            threadId,
                            [CodexAppServerProtocol.TextUserInput.FromText(instruction.Content)],
                            turnId),
                        timeout,
                        cancellationToken);
                    RequireMatchingId(response.TurnId, turnId, "steered turn");
                    instruction.Accept();
                    current = null;
                    sending = false;
                }
                finally { additiveInputGate.Release(); }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The provider turn ended; its steering lane ends with it. Codex may have taken an instruction whose answer
            // did not arrive, and its sender is told that it was not delivered.
            if (sending) uncertain();
            current?.Close();
        }
        catch (Exception exception)
        {
            current?.Reject(exception);
            throw;
        }
    }

    private static async Task<CodexAppServerResult> CollectAsync(
        CodexAppServerConnection connection,
        CodexAppServerNotificationCollector notifications,
        string threadId,
        string turnId,
        Func<CodexAppServerProtocol.DynamicToolCallParams,
            IReadOnlyList<CodexAppServerOutputItem>, CancellationToken,
            Task<CodexAppServerProtocol.DynamicToolCallResponse>>? orderedDynamicToolHandler,
        Func<string, ValueTask>? onContentDelta,
        Func<string, ValueTask>? onReasoningDelta,
        Func<HarnessSubagentActivity, ValueTask>? onSubagentActivity,
        Func<IReadOnlyList<CodexAppServerOutputItem>, CancellationToken, Task>? onOutputCompleted,
        Action<HarnessTurnUsage>? onUsageUpdated,
        TimeSpan inactivityTimeout,
        CancellationToken cancellationToken,
        Action onContextCheckpoint,
        GuidanceTransport? guidance = null,
        IRunSteeringSource? steering = null,
        SemaphoreSlim? additiveInputGate = null,
        // The caller's own stop, which cancellationToken also carries, and whether the thread took no steering instruction
        // that its sender believes undelivered.
        CancellationToken stopped = default,
        Func<CancellationToken, Task<bool>>? steeringSettled = null)
    {
        var assistant = new StringBuilder();
        var reasoning = new StringBuilder();
        var pendingOutput = new List<OutputItemBuilder>();
        var assistantBytes = 0;
        var reasoningBytes = 0;
        var hasAssistantItem = false;
        string? activeAssistantItemId = null;
        var activeAssistantStartLength = 0;
        var activeAssistantStartBytes = 0;
        string? activeReasoningItemId = null;
        var terminal = false;
        long terminalSequence = 0;
        HarnessTurnUsage? usage = null;
        var step = 0;
        var contextCheckpoint = false;
        var guidanceBoundary = false;
        var guidanceStopped = false;
        var nativeCompacting = false;
        var finalAnswer = false;
        var assistantItemStarted = false;
        var composingTools = new HashSet<string>(StringComparer.Ordinal);
        CodexAppServerRemoteException? checkpointInterruptRejection = null;
        var answeredCalls = 0;
        var guidanceInFlight = false;
        var limited = false;
        // A notification that was read and not yet handled, and whether notificationWait still holds an unread one.
        SequencedNotification? arrived = null;
        var waiting = true;

        TimeoutException CheckpointTimeout() => new(
            "Codex app-server did not settle the context checkpoint within its configured timeout.",
            checkpointInterruptRejection);

        using var pendingWaits = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Task<SequencedNotification> notificationWait =
            notifications.ReadAsync(pendingWaits.Token).AsTask();
        Task<SequencedServerRequest> requestWait = notifications
            .ReadServerRequestAsync(pendingWaits.Token).AsTask();
        // Every request this turn receives is answered: by its handling below, or, when
        // the turn stops first, by the refusal in finally. A native turn never waits on
        // a request Harness took and then abandoned.
        CodexAppServerRequest? unanswered = null;
        var refusedOutOfOrder = -1L;
        CodexAppServerProtocol.TokenUsageBreakdown? previousTotal = null;
        try
        {
            while (true)
            {
                try
                {
                    await Task.WhenAny(notificationWait, requestWait)
                        .WaitAsync(inactivityTimeout, pendingWaits.Token);
                }
                catch (TimeoutException)
                {
                    if (contextCheckpoint)
                        throw CheckpointTimeout();
                    var partial = PartialTurn(pendingOutput);
                    if (partial.Content is not null || partial.ReasoningContent is not null)
                        throw new CodexAppServerPartialTimeoutException(partial);
                    throw new TimeoutException(
                        "Codex app-server did not make progress within its configured timeout.");
                }

                // Notifications are processed first so a queued terminal cannot be bypassed by
                // a simultaneously actionable request. A request observed with that terminal is
                // rejected below rather than being executed against a completed turn.
                if (notificationWait.IsCompleted)
                {
                    var sequencedNotification = await notificationWait;
                    waiting = false;
                    do
                    {
                        var notification = sequencedNotification.Value;
                        arrived = sequencedNotification;
                        pendingWaits.Token.ThrowIfCancellationRequested();
                        arrived = null;
                        if (terminal)
                            throw new CodexAppServerProtocolException("Codex app-server sent a duplicate or out-of-order terminal notification.");
                        switch (notification.Method)
                        {
                            case CodexAppServerProtocol.AgentMessageDeltaMethod:
                            case CodexAppServerProtocol.ReasoningTextDeltaMethod:
                            case CodexAppServerProtocol.ReasoningSummaryTextDeltaMethod:
                                {
                                    var delta = Deserialize<CodexAppServerProtocol.ScopedDeltaNotification>(notification.Params, notification.Method);
                                    ValidateScope(delta.ThreadId, delta.TurnId, threadId, turnId);
                                    // Output generated after the settled checkpoint exchange is
                                    // obsolete. The next invocation uses reconstructed history.
                                    if (contextCheckpoint) break;
                                    var itemId = RequireId(delta.ItemId, "item");
                                    if (notification.Method == CodexAppServerProtocol.AgentMessageDeltaMethod)
                                    {
                                        if (activeAssistantItemId is null)
                                        {
                                            activeAssistantItemId = itemId;
                                            assistantBytes = BeginBoundedItem(
                                                assistant, hasAssistantItem, assistantBytes,
                                                HarnessProviderLimits.MaxAssistantContentBytes,
                                                "assistant");
                                            hasAssistantItem = true;
                                            activeAssistantStartLength = assistant.Length;
                                            activeAssistantStartBytes = assistantBytes;
                                        }
                                        activeAssistantItemId = RequireMatchingItemId(
                                            activeAssistantItemId, itemId, "assistant");
                                        assistantBytes = AppendBoundedContent(
                                            assistant, delta.Delta, assistantBytes,
                                            HarnessProviderLimits.MaxAssistantContentBytes, "assistant");
                                        AppendOutput(pendingOutput, reasoning: false, itemId, delta.Delta);
                                        if (onContentDelta is not null)
                                            await onContentDelta(delta.Delta);
                                    }
                                    else
                                    {
                                        if (!string.Equals(
                                                activeReasoningItemId, itemId,
                                                StringComparison.Ordinal))
                                        {
                                            reasoningBytes = BeginBoundedItem(
                                                reasoning,
                                                activeReasoningItemId is not null,
                                                reasoningBytes,
                                                HarnessProviderLimits.MaxReasoningContentBytes,
                                                "reasoning");
                                            activeReasoningItemId = itemId;
                                        }
                                        reasoningBytes = AppendBoundedContent(
                                            reasoning, delta.Delta, reasoningBytes,
                                            HarnessProviderLimits.MaxReasoningContentBytes, "reasoning");
                                        AppendOutput(pendingOutput, reasoning: true, itemId, delta.Delta);
                                        if (onReasoningDelta is not null)
                                            await onReasoningDelta(delta.Delta);
                                    }
                                    break;
                                }
                            case CodexAppServerProtocol.ItemStartedMethod:
                                {
                                    var item = Deserialize<CodexAppServerProtocol.ItemStartedNotification>(
                                        notification.Params, notification.Method);
                                    ValidateScope(item.ThreadId, item.TurnId, threadId, turnId);
                                    RequireObject(item.Item, "started item");
                                    await PublishSubagentActivityAsync(
                                        item.Item, onSubagentActivity);
                                    if (item.Item.TryGetProperty("type", out var compactingType)
                                        && compactingType.ValueKind == JsonValueKind.String && ReadText(compactingType) == "contextCompaction")
                                    {
                                        nativeCompacting = true;
                                        guidanceBoundary = false;
                                    }
                                    if (item.Item.TryGetProperty("type", out var agentType)
                                        && agentType.ValueKind == JsonValueKind.String && ReadText(agentType) == "agentMessage"
                                        && !IsAsyncMessage(item.Item))
                                    {
                                        assistantItemStarted = true;
                                        if (item.Item.TryGetProperty("phase", out var phase)
                                            && phase.ValueKind == JsonValueKind.String && ReadText(phase) == "final_answer")
                                        {
                                            finalAnswer = true;
                                            guidanceBoundary = false;
                                        }
                                    }
                                    // Native versions may emit this only after argument
                                    // generation. Do not infer composition from reasoning
                                    // or generic provider activity when it is absent.
                                    if (item.Item.TryGetProperty("type", out var startedType)
                                        && startedType.ValueKind == JsonValueKind.String
                                        && ReadText(startedType) == "dynamicToolCall")
                                    {
                                        if (!item.Item.TryGetProperty("id", out var startedId)
                                            || startedId.ValueKind != JsonValueKind.String)
                                            throw new CodexAppServerProtocolException(
                                                "Codex app-server started dynamic tool omitted a valid item ID.");
                                        var itemId = RequireId(ReadText(startedId), "dynamic tool item");
                                        if (!composingTools.Contains(itemId))
                                        {
                                            if (composingTools.Count >= MaxComposingToolItems)
                                                throw new CodexAppServerProtocolException(
                                                    "Codex app-server exceeded the outstanding dynamic-tool item limit.");
                                            composingTools.Add(itemId);
                                        }
                                    }
                                    break;
                                }
                            case CodexAppServerProtocol.ItemCompletedMethod:
                                {
                                    var item = Deserialize<CodexAppServerProtocol.ItemCompletedNotification>(notification.Params, notification.Method);
                                    ValidateScope(item.ThreadId, item.TurnId, threadId, turnId);
                                    RequireObject(item.Item, "completed item");
                                    await PublishSubagentActivityAsync(
                                        item.Item, onSubagentActivity);
                                    if (contextCheckpoint) break;
                                    if (item.Item.TryGetProperty("type", out var compactingType)
                                        && compactingType.ValueKind == JsonValueKind.String && ReadText(compactingType) == "contextCompaction")
                                    {
                                        nativeCompacting = false;
                                        if (guidance is not null) await guidance.Compacted(cancellationToken);
                                        guidanceBoundary = !finalAnswer;
                                    }
                                    if (!item.Item.TryGetProperty("id", out var idElement) || idElement.ValueKind != JsonValueKind.String)
                                        throw new CodexAppServerProtocolException("Codex app-server item/completed omitted a valid item ID.");
                                    var itemId = RequireId(ReadText(idElement), "item");
                                    if (item.Item.TryGetProperty("type", out var completedType)
                                        && completedType.ValueKind == JsonValueKind.String
                                        && ReadText(completedType) == "dynamicToolCall")
                                        composingTools.Remove(itemId);
                                    if (item.Item.TryGetProperty("type", out var type) && ReadText(type) == "agentMessage")
                                    {
                                        var asyncMessage = IsAsyncMessage(item.Item);
                                        if (!asyncMessage)
                                        {
                                            assistantItemStarted = false;
                                            var phase = item.Item.TryGetProperty("phase", out var declaredPhase)
                                                && declaredPhase.ValueKind == JsonValueKind.String ? ReadText(declaredPhase) : null;
                                            finalAnswer |= phase == "final_answer";
                                            guidanceBoundary = !finalAnswer && phase == "commentary";
                                        }
                                        if (!item.Item.TryGetProperty("text", out var text) || text.ValueKind != JsonValueKind.String)
                                            throw new CodexAppServerProtocolException("Codex app-server completed agent message omitted valid text.");
                                        var completedText = ReadText(text);
                                        if (activeAssistantItemId is null)
                                        {
                                            assistantBytes = BeginBoundedItem(
                                                assistant, hasAssistantItem, assistantBytes,
                                                HarnessProviderLimits.MaxAssistantContentBytes,
                                                "assistant");
                                            hasAssistantItem = true;
                                            assistantBytes = AppendBoundedContent(
                                                assistant, completedText, assistantBytes,
                                                HarnessProviderLimits.MaxAssistantContentBytes, "assistant");
                                            pendingOutput.Add(new(false, itemId, completedText!));
                                        }
                                        else if (asyncMessage)
                                        {
                                            // It goes before the item that still streams, and is saved with it.
                                            var inserted = new StringBuilder();
                                            var insertedBytes = AppendBoundedContent(
                                                inserted, completedText + "\n", assistantBytes,
                                                HarnessProviderLimits.MaxAssistantContentBytes, "assistant") - assistantBytes;
                                            assistant.Insert(activeAssistantStartLength, inserted);
                                            activeAssistantStartLength += inserted.Length;
                                            activeAssistantStartBytes += insertedBytes;
                                            assistantBytes += insertedBytes;
                                            var active = pendingOutput.FindIndex(output => !output.Reasoning
                                                && string.Equals(output.ItemId, activeAssistantItemId, StringComparison.Ordinal));
                                            pendingOutput.Insert(active < 0 ? pendingOutput.Count : active,
                                                new(false, itemId, completedText!));
                                            break;
                                        }
                                        else
                                        {
                                            RequireMatchingItemId(activeAssistantItemId, itemId, "completed assistant");
                                            assistantBytes = ReplaceBoundedSuffix(
                                                assistant, activeAssistantStartLength, activeAssistantStartBytes,
                                                completedText,
                                                HarnessProviderLimits.MaxAssistantContentBytes, "assistant");
                                            ReplaceOutput(pendingOutput, itemId, completedText!);
                                            activeAssistantItemId = null;
                                        }
                                        if (onOutputCompleted is not null)
                                        {
                                            // Ownership transfers only after durable acknowledgement.
                                            // A failed callback leaves this prefix available to the
                                            // existing partial-output recovery path.
                                            // Blank output is not a message: as at a turn's end and before a
                                            // tool call, it is not saved.
                                            var completedOutput = OutputItems(pendingOutput)
                                                .Where(completed => !string.IsNullOrWhiteSpace(completed.Text)).ToArray();
                                            if (completedOutput.Length != 0)
                                                await onOutputCompleted(completedOutput, cancellationToken);
                                            pendingOutput.Clear();
                                        }
                                    }
                                    break;
                                }
                            case CodexAppServerProtocol.ThreadTokenUsageUpdatedMethod:
                                {
                                    var updated = Deserialize<CodexAppServerProtocol.ThreadTokenUsageUpdatedNotification>(
                                        notification.Params, notification.Method);
                                    ValidateScope(updated.ThreadId, updated.TurnId, threadId, turnId);
                                    if (updated.TokenUsage is null)
                                        throw new CodexAppServerProtocolException("Codex app-server omitted required token-usage metadata.");
                                    var total = ValidateTokenUsage(updated.TokenUsage.Total, "total");
                                    var latest = ValidateTokenUsage(updated.TokenUsage.Last, "last");
                                    if (updated.TokenUsage.ModelContextWindow is <= 0
                                        or > ProviderTelemetryContract.MaxJsonSafeInteger)
                                        throw new CodexAppServerProtocolException(
                                            "Codex app-server returned an invalid model context window.");
                                    usage = AccumulateUsage(
                                        usage, BilledSince(previousTotal, total, latest), latest.TotalTokens,
                                        updated.TokenUsage.ModelContextWindow);
                                    previousTotal = total;
                                    // Codex reports a response's tokens once all of its calls are answered, before its next request.
                                    step++;
                                    onUsageUpdated?.Invoke(usage);
                                    break;
                                }
                            case CodexAppServerProtocol.TurnCompletedMethod:
                                {
                                    var completedTurn = Deserialize<CodexAppServerProtocol.TurnCompletedNotification>(notification.Params, notification.Method);
                                    if (completedTurn.Turn is null)
                                        throw new CodexAppServerProtocolException("Codex app-server omitted the completed turn.");
                                    ValidateScope(completedTurn.ThreadId, completedTurn.Turn.Id, threadId, turnId);
                                    terminal = true;
                                    terminalSequence = sequencedNotification.Sequence;
                                    var status = completedTurn.Turn.Status;
                                    if (status is not ("completed" or "failed" or "interrupted"))
                                        throw new CodexAppServerProtocolException("Codex app-server turn/completed returned a non-terminal status.");
                                    if (status == "failed")
                                    {
                                        // Native error text is unbounded; keep it to the native error-message bound.
                                        var failure = completedTurn.Turn.Error?.Message is { } nativeError
                                            ? TextBounds.Truncate(nativeError, CodexAppServerClient.MaxErrorLength)
                                            : "Codex app-server turn failed.";
                                        limited = completedTurn.Turn.Error?.Limited == true;
                                        var now = DateTimeOffset.UtcNow;
                                        throw new CodexAppServerProtocolException(failure, limited
                                            ? new NativeRateLimitException(failure, completedTurn.Turn.Error!.UsageLimited
                                                ? connection.RateLimits?.ExhaustedUntil(now) - now : null) : null);
                                    }
                                    if (status == "interrupted" && !contextCheckpoint)
                                        throw new OperationCanceledException("Codex app-server turn was interrupted.");
                                    break;
                                }
                        }
                        notifications.AcknowledgeNotification(
                            sequencedNotification.Sequence);
                    } while (notifications.TryRead(out sequencedNotification));
                    notificationWait = notifications.ReadAsync(pendingWaits.Token).AsTask();
                    waiting = true;
                }

                if (terminal && requestWait.IsCompleted)
                {
                    var outOfOrderRequest = await requestWait;
                    var errorMessage = outOfOrderRequest.Sequence >= terminalSequence
                        ? "Actionable request arrived at or after turn completion."
                        : "Actionable request was queued before turn completion but could not be safely executed.";
                    if (!contextCheckpoint)
                    {
                        refusedOutOfOrder = outOfOrderRequest.Sequence;
                        await TryRespondErrorAsync(connection, outOfOrderRequest.Value, -32600, errorMessage);
                        throw new CodexAppServerProtocolException(errorMessage);
                    }
                    await connection.RespondErrorAsync(outOfOrderRequest.Value, -32600, errorMessage,
                        cancellationToken: pendingWaits.Token);
                    notifications.AcknowledgeRequest(outOfOrderRequest.Sequence);
                    terminalSequence = Math.Max(terminalSequence, outOfOrderRequest.Sequence);
                    requestWait = notifications.ReadServerRequestAsync(pendingWaits.Token).AsTask();
                }

                if (terminal)
                {
                    // A read already in progress provides a deterministic observation boundary:
                    // accept success only if no duplicate terminal or actionable request was already
                    // parsed by the connection when the first terminal was drained.
                    // Channel continuations may still be scheduled for an earlier
                    // request even though a later terminal was already read. Track
                    // explicit acknowledgements, not read-task completion timing.
                    if (notifications.HasUnprocessedRequests
                        || notifications.HasReceivedAfter(terminalSequence))
                    {
                        await Task.WhenAny(notificationWait, requestWait);
                        continue;
                    }
                    pendingWaits.Token.ThrowIfCancellationRequested();
                    return new(
                        threadId,
                        turnId,
                        "completed",
                        contextCheckpoint ? "" : assistant.ToString(),
                        contextCheckpoint ? "" : reasoning.ToString(),
                        OutputItems(pendingOutput),
                        usage,
                        ContextCheckpoint: contextCheckpoint);
                }
                if (requestWait.IsCompleted)
                {
                    var sequencedRequest = await requestWait;
                    if (notifications.HasUnprocessedNotificationBefore(
                            sequencedRequest.Sequence))
                    {
                        await notificationWait;
                        continue;
                    }
                    var request = sequencedRequest.Value;
                    notifications.AcknowledgeRequest(sequencedRequest.Sequence);
                    unanswered = request;
                    requestWait = notifications.ReadServerRequestAsync(pendingWaits.Token).AsTask();
                    if (contextCheckpoint)
                    {
                        // The callback that admitted maintenance already persisted its exchange.
                        // Never execute queued side effects against the superseded invocation.
                        await connection.RespondErrorAsync(request, -32600,
                            "Context checkpoint in progress; this tool was not executed.",
                            cancellationToken: pendingWaits.Token);
                        unanswered = null;
                        continue;
                    }
                    if (!string.Equals(request.Method, CodexAppServerProtocol.DynamicToolCallMethod, StringComparison.Ordinal))
                    {
                        await connection.RespondErrorAsync(request, -32601, "Unsupported Codex app-server request.", cancellationToken: cancellationToken);
                        unanswered = null;
                        throw new CodexAppServerProtocolException("Codex app-server sent an unknown actionable request.");
                    }
                    CodexAppServerProtocol.DynamicToolCallParams toolCall;
                    try
                    {
                        toolCall = Deserialize<CodexAppServerProtocol.DynamicToolCallParams>(request.Params, request.Method);
                        ValidateScope(toolCall.ThreadId, toolCall.TurnId, threadId, turnId);
                        // Harness advertises root functions; the pinned native handler
                        // preserves their null namespace through direct and code-mode calls.
                        if (toolCall.Namespace is not null)
                            throw new CodexAppServerProtocolException(
                                "Codex app-server requested an unconfigured dynamic-tool namespace.");
                        RequireBoundedId(
                            toolCall.CallId, "tool call", HarnessProviderLimits.MaxToolCallIdLength);
                        RequireBoundedId(
                            toolCall.Tool, "tool", HarnessProviderLimits.MaxToolNameLength);
                        if (toolCall.Arguments.ValueKind == JsonValueKind.Undefined)
                            throw new CodexAppServerProtocolException(
                                "Codex app-server omitted dynamic-tool arguments.");
                        var argumentBytes = Encoding.UTF8.GetByteCount(toolCall.Arguments.GetRawText());
                        if (argumentBytes > HarnessProviderLimits.MaxToolArgumentsBytes)
                        {
                            // Preserve the trustworthy call identity and ordered output,
                            // but keep none of the oversized text in Core's durable call.
                            // The existing admission path records and answers this failed
                            // call, letting Codex correct it without restarting the turn.
                            using var omittedArguments = JsonDocument.Parse(
                                HarnessToolCall.OversizedArgumentsPlaceholder(argumentBytes));
                            toolCall = toolCall with
                            {
                                Arguments = omittedArguments.RootElement.Clone(),
                                OversizedArgumentBytes = argumentBytes
                            };
                        }
                    }
                    catch (CodexAppServerProtocolException)
                    {
                        unanswered = null;
                        await TryRespondErrorAsync(connection, request, -32602, "Invalid dynamic-tool call parameters.");
                        throw;
                    }
                    if (orderedDynamicToolHandler is null)
                    {
                        await connection.RespondErrorAsync(request, -32601, "Dynamic tools are not configured.", cancellationToken: cancellationToken);
                        unanswered = null;
                        throw new CodexAppServerProtocolException("Codex app-server requested an unconfigured dynamic tool.");
                    }
                    if (activeAssistantItemId is not null)
                        throw new CodexAppServerProtocolException(
                            "Codex app-server requested a dynamic tool before completing its active assistant item.");
                    // Some protocol versions use different item and invocation IDs.
                    // Only exact correspondence releases an item at argument receipt;
                    // otherwise its explicit completion (or turn exit) releases it.
                    composingTools.Remove(toolCall.CallId);
                    var precedingOutput = OutputItems(pendingOutput);
                    pendingOutput.Clear();
                    var handlerTask = orderedDynamicToolHandler(toolCall with { Step = step }, precedingOutput, cancellationToken)
                        ?? throw new CodexAppServerProtocolException("Dynamic-tool callback returned no response.");
                    var response = await handlerTask.WaitAsync(cancellationToken)
                        ?? throw new CodexAppServerProtocolException("Dynamic-tool callback returned no response.");
                    if (response.ContextCheckpointRequested)
                    {
                        onContextCheckpoint();
                        contextCheckpoint = true;
                        // Bound the whole checkpoint, including pipe writes and draining
                        // obsolete output. Cancel the actual I/O, not just its awaiter.
                        pendingWaits.CancelAfter(inactivityTimeout);
                    }
                    await connection.RespondAsync(
                        request, response, timeout: inactivityTimeout,
                        cancellationToken: pendingWaits.Token);
                    unanswered = null;
                    answeredCalls++;
                    guidanceBoundary = !response.ContextCheckpointRequested && !finalAnswer;
                    if (response.ContextCheckpointRequested)
                    {
                        try
                        {
                            await connection.RequestAsync<CodexAppServerProtocol.TurnInterruptResponse>(
                                CodexAppServerProtocol.TurnInterruptMethod,
                                new CodexAppServerProtocol.TurnInterruptParams(threadId, turnId),
                                inactivityTimeout, pendingWaits.Token);
                        }
                        catch (CodexAppServerRemoteException exception)
                        {
                            // Natural completion can win the race after our tool response.
                            // A rejected interrupt is not proof of failure or success: require
                            // the matching terminal under the original checkpoint deadline.
                            checkpointInterruptRejection = exception;
                        }
                    }
                }
                if (guidanceBoundary && !guidanceStopped && !terminal && !contextCheckpoint && !nativeCompacting
                    && !finalAnswer && !assistantItemStarted && activeAssistantItemId is null && composingTools.Count == 0
                    && !notificationWait.IsCompleted && !requestWait.IsCompleted && !notifications.HasUnprocessedRequests
                    && steering?.HasPendingInput != true && guidance is not null && additiveInputGate is not null)
                {
                    guidanceBoundary = false;
                    // This is the provider's legal additive-input route, not a
                    // claim that Core can pause unseen native inference. Never
                    // create a turn or fall back to interrupt/reconstruction.
                    guidanceInFlight = true;
                    guidanceStopped = !await DeliverGuidanceAsync(connection, threadId, turnId, guidance,
                        steering, additiveInputGate, cancellationToken,
                        () => !terminal && !finalAnswer && !nativeCompacting && !contextCheckpoint
                            && !assistantItemStarted && activeAssistantItemId is null && composingTools.Count == 0
                            && !notificationWait.IsCompleted && !requestWait.IsCompleted && !notifications.HasUnprocessedRequests);
                    guidanceInFlight = false;
                }
            }
        }
        catch (OperationCanceledException) when (contextCheckpoint
            && pendingWaits.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw CheckpointTimeout();
        }
        catch (OperationCanceledException exception)
        {
            var kept = stopped.IsCancellationRequested ? await KeepStoppedThreadAsync() : null;
            var partial = PartialTurn(pendingOutput) with { Kept = kept };
            if (partial.Content is not null || partial.ReasoningContent is not null || kept is not null)
                throw new CodexAppServerPartialCancellationException(exception, partial);
            throw;
        }
        catch (Exception exception)
        {
            // A failed transport completes the collector channel with its failure;
            // a pending read reports that failure wrapped in ChannelClosedException.
            // Surface the transport failure itself, not the channel mechanics.
            var failure = exception is ChannelClosedException { InnerException: CodexAppServerProtocolException transport }
                ? transport : exception;
            var partial = PartialTurn(pendingOutput);
            // Codex keeps the thread of a turn that a usage limit or an overload ended, with all that the turn finished.
            if (limited && partial is { Content: null, ReasoningContent: null } && additiveInputGate?.CurrentCount != 0)
                partial = partial with { Kept = new(threadId, turnId, answeredCalls) };
            if (partial.Content is not null || partial.ReasoningContent is not null || partial.Kept is not null)
            {
                if (failure is CodexAppServerProtocolException protocol)
                    throw new CodexAppServerPartialProtocolException(protocol, partial);
                throw new CodexAppServerPartialFailureException(failure, partial);
            }
            if (!ReferenceEquals(failure, exception))
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failure);
            throw;
        }
        finally
        {
            pendingWaits.Cancel();
            await IgnoreCancellationAsync(notificationWait);
            await IgnoreCancellationAsync(requestWait);
            if (unanswered is not null)
                await TryRespondErrorAsync(connection, unanswered, -32600,
                    "The Codex turn stopped before this request was answered; it did not complete.");
            if (requestWait.IsCompletedSuccessfully && requestWait.Result.Sequence != refusedOutOfOrder)
                await TryRespondErrorAsync(connection, requestWait.Result.Value,
                    CodexAppServerConnection.UncollectedRequestErrorCode, CodexAppServerConnection.UncollectedRequestError);
        }

        throw new InvalidOperationException("Codex app-server collection ended without a terminal result.");

        // Codex ends an interrupted turn at once and keeps its thread: the turn's input, each finished item and each answered
        // call. Only the turn's own terminal event proves that; anything less, and the next turn starts a new thread.
        async Task<NativeKeptTurn?> KeepStoppedThreadAsync()
        {
            if (terminal || contextCheckpoint || guidanceInFlight) return null;
            using var deadline = new CancellationTokenSource(StopSettlement);
            try
            {
                // Before the open call is refused (below): an answer first would start one more model request.
                await connection.RequestAsync<CodexAppServerProtocol.TurnInterruptResponse>(
                    CodexAppServerProtocol.TurnInterruptMethod,
                    new CodexAppServerProtocol.TurnInterruptParams(threadId, turnId), StopSettlement, deadline.Token);
                var ended = arrived is { } read && EndsTurn(read);
                if (waiting)
                {
                    waiting = false;
                    await IgnoreCancellationAsync(notificationWait);
                    if (!ended && notificationWait.IsCompletedSuccessfully) ended = EndsTurn(notificationWait.Result);
                }
                while (!ended) ended = EndsTurn(await notifications.ReadAsync(deadline.Token));
                if (steeringSettled is not null && !await steeringSettled(deadline.Token)) return null;
                // Codex drops the message it was still writing. The person has read it, so the thread gets it as well.
                if (activeAssistantItemId is not null
                    && pendingOutput.Find(item => !item.Reasoning && item.ItemId == activeAssistantItemId)?.Text.ToString() is { } unfinished
                    && !string.IsNullOrWhiteSpace(unfinished))
                    await connection.RequestAsync<CodexAppServerProtocol.ThreadInjectItemsResponse>(
                        CodexAppServerProtocol.ThreadInjectItemsMethod,
                        new CodexAppServerProtocol.ThreadInjectItemsParams(threadId, [CodexMessageTranslator.AssistantText(unfinished)]),
                        StopSettlement, deadline.Token);
                return new(threadId, turnId, answeredCalls);
            }
            // The turn is stopped either way. What is lost is only the proof that its thread can go on.
            catch (Exception exception) when (exception is OperationCanceledException or TimeoutException or ChannelClosedException
                or CodexAppServerProtocolException or CodexAppServerRemoteException or ProviderUnavailableException or IOException)
            {
                return null;
            }
        }

        // The rest of a stopped turn's events: a message that was finished in the meantime is in the thread.
        bool EndsTurn(SequencedNotification received)
        {
            var notification = received.Value;
            if (notification.Method == CodexAppServerProtocol.TurnCompletedMethod)
            {
                var completed = Deserialize<CodexAppServerProtocol.TurnCompletedNotification>(notification.Params, notification.Method);
                ValidateScope(completed.ThreadId, completed.Turn?.Id!, threadId, turnId);
                if (completed.Turn!.Status is not ("interrupted" or "completed"))
                    throw new CodexAppServerProtocolException("Codex app-server did not confirm the interrupt.");
                return true;
            }
            if (notification.Method == CodexAppServerProtocol.ItemCompletedMethod)
            {
                var item = Deserialize<CodexAppServerProtocol.ItemCompletedNotification>(notification.Params, notification.Method);
                ValidateScope(item.ThreadId, item.TurnId, threadId, turnId);
                RequireObject(item.Item, "completed item");
                if (item.Item.TryGetProperty("type", out var type) && ReadText(type) == "agentMessage"
                    && item.Item.TryGetProperty("id", out var id) && item.Item.TryGetProperty("text", out var text))
                {
                    var itemId = RequireId(ReadText(id), "item");
                    if (Encoding.UTF8.GetByteCount(ReadText(text)) > HarnessProviderLimits.MaxAssistantContentBytes)
                        throw new CodexAppServerProtocolException("Codex app-server assistant output exceeded its size limit.");
                    ReplaceOutput(pendingOutput, itemId, ReadText(text));
                    if (itemId == activeAssistantItemId) activeAssistantItemId = null;
                }
            }
            notifications.AcknowledgeNotification(received.Sequence);
            return false;
        }
    }

    // How long a stopped turn may take to confirm that it ended. Codex answers in milliseconds.
    private static readonly TimeSpan StopSettlement = TimeSpan.FromSeconds(5);

    internal static async Task<bool> DeliverGuidanceAsync(CodexAppServerConnection connection,
        string threadId, string turnId, GuidanceTransport guidance, IRunSteeringSource? steering,
        SemaphoreSlim additiveInputGate, CancellationToken callerToken, Func<bool>? boundaryStillSafe = null)
    {
        GuidanceOffer? offer = null;
        var attempted = false;
        var accepted = false;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(callerToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            offer = await guidance.Prepare(deadline.Token);
            if (offer is null || steering?.HasPendingInput == true || boundaryStillSafe?.Invoke() == false
                || !await additiveInputGate.WaitAsync(0, callerToken)) return true;
            try
            {
                if (steering?.HasPendingInput == true || boundaryStillSafe?.Invoke() == false
                    || !await offer.BeforeSend(deadline.Token)) return true;
                attempted = true;
                // A notice audited while input arrived remains uncertain rather
                // than being acknowledged by an unrelated later model response.
                if (steering?.HasPendingInput == true || boundaryStillSafe?.Invoke() == false) return false;
                var response = await connection.RequestAsync<CodexAppServerProtocol.TurnSteerResponse>(
                    CodexAppServerProtocol.TurnSteerMethod,
                    new CodexAppServerProtocol.TurnSteerParams(threadId,
                        [CodexAppServerProtocol.TextUserInput.FromText(offer.Content)], turnId),
                    TimeSpan.FromSeconds(5), deadline.Token);
                RequireMatchingId(response.TurnId, turnId, "guidance turn");
                accepted = true;
                return true;
            }
            finally { additiveInputGate.Release(); }
        }
        catch (Exception error) when (!callerToken.IsCancellationRequested
            && (error is CodexAppServerProtocolException or TimeoutException or IOException
                or Npgsql.NpgsqlException || error is OperationCanceledException && deadline.IsCancellationRequested))
        {
            // Optional input rejection/uncertainty does not abort the current
            // task. Stop attempts after a potentially transmitted write.
            return !attempted;
        }
        finally
        {
            if (attempted && offer is not null)
            {
                using var receiptDeadline = CancellationTokenSource.CreateLinkedTokenSource(callerToken);
                receiptDeadline.CancelAfter(TimeSpan.FromSeconds(2));
                try { await offer.Settled(accepted, receiptDeadline.Token); }
                catch (Exception error) when (!callerToken.IsCancellationRequested
                    && (error is Npgsql.NpgsqlException or TimeoutException
                        || error is OperationCanceledException && receiptDeadline.IsCancellationRequested))
                { /* Persisted pending state remains unknown; it is never a confirmed comparison baseline. */ }
            }
        }
    }

    internal static async ValueTask PublishSubagentActivityAsync(
        JsonElement item,
        Func<HarnessSubagentActivity, ValueTask>? callback)
    {
        if (callback is null || item.ValueKind != JsonValueKind.Object
            || !item.TryGetProperty("type", out var type)
            || type.ValueKind != JsonValueKind.String) return;

        if (ReadText(type) == "subAgentActivity")
        {
            var id = RequireSubagentId(item, "agentThreadId");
            var kind = RequireString(item, "kind", "subagent activity kind");
            var activity = kind switch
            {
                "started" or "interacted" => HarnessSubagentActivityKind.Started,
                "interrupted" => HarnessSubagentActivityKind.Stopped,
                _ => throw new CodexAppServerProtocolException(
                    "Codex app-server returned an unknown subagent activity kind.")
            };
            await callback(new(id, activity));
            return;
        }

        if (ReadText(type) != "collabAgentToolCall") return;
        var tool = RequireString(item, "tool", "collaboration tool");
        var status = RequireString(item, "status", "collaboration tool status");
        if (!item.TryGetProperty("receiverThreadIds", out var receivers)
            || receivers.ValueKind != JsonValueKind.Array
            || receivers.GetArrayLength() > 64
            || !item.TryGetProperty("agentsStates", out var states)
            || states.ValueKind != JsonValueKind.Object)
            throw new CodexAppServerProtocolException(
                "Codex app-server returned invalid collaboration state.");

        var stateIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var state in states.EnumerateObject())
        {
            if (stateIds.Count >= 64)
                throw new CodexAppServerProtocolException(
                    "Codex app-server returned too many collaboration states.");
            var id = ValidateSubagentId(state.Name);
            if (state.Value.ValueKind != JsonValueKind.Object
                || !state.Value.TryGetProperty("status", out var stateStatus)
                || stateStatus.ValueKind != JsonValueKind.String)
                throw new CodexAppServerProtocolException(
                    "Codex app-server returned invalid agent state.");
            var activity = ReadText(stateStatus) switch
            {
                "pendingInit" or "running" => HarnessSubagentActivityKind.Started,
                "interrupted" or "completed" or "errored" or "shutdown" or "notFound" =>
                    HarnessSubagentActivityKind.Stopped,
                _ => throw new CodexAppServerProtocolException(
                    "Codex app-server returned an unknown agent status.")
            };
            stateIds.Add(id);
            await callback(new(id, activity));
        }

        if (status is not ("inProgress" or "completed" or "failed"))
            throw new CodexAppServerProtocolException(
                "Codex app-server returned an unknown collaboration tool status.");
        foreach (var receiver in receivers.EnumerateArray())
        {
            if (receiver.ValueKind != JsonValueKind.String)
                throw new CodexAppServerProtocolException(
                    "Codex app-server returned an invalid collaboration receiver.");
            var id = ValidateSubagentId(ReadText(receiver));
            if (stateIds.Contains(id)) continue;
            if (tool == "spawnAgent" && status == "completed")
                await callback(new(id, HarnessSubagentActivityKind.Started));
            else if (tool == "closeAgent" && status == "completed")
                await callback(new(id, HarnessSubagentActivityKind.Stopped));
        }
    }

    /// <summary>
    /// A message the model sent with its send_message_to_user_async tool (GPT-6.2
    /// and later). It arrives complete, at any point of the turn, also while another message streams.
    /// Native labels it final_answer, but the turn goes on after it.
    /// </summary>
    private static bool IsAsyncMessage(JsonElement item) =>
        item.TryGetProperty("delivery", out var delivery)
        && delivery.ValueKind == JsonValueKind.String && ReadText(delivery) == "async";

    private static string RequireSubagentId(JsonElement value, string property) =>
        value.TryGetProperty(property, out var id) && id.ValueKind == JsonValueKind.String
            ? ValidateSubagentId(ReadText(id))
            : throw new CodexAppServerProtocolException(
                "Codex app-server returned an invalid subagent identifier.");

    private static string ValidateSubagentId(string? value) =>
        !string.IsNullOrWhiteSpace(value) && TextBounds.IsPersistable(value)
            && value == value.Trim() && value.Length <= 500
            ? value
            : throw new CodexAppServerProtocolException(
                "Codex app-server returned an invalid subagent identifier.");

    private static string RequireString(
        JsonElement value,
        string property,
        string description) =>
        value.TryGetProperty(property, out var result)
        && result.ValueKind == JsonValueKind.String
        && !string.IsNullOrWhiteSpace(ReadText(result))
            ? ReadText(result)
            : throw new CodexAppServerProtocolException(
                $"Codex app-server returned an invalid {description}.");

    /// <summary>An output item while its deltas arrive: they are appended, never copied per delta.</summary>
    private sealed class OutputItemBuilder(bool reasoning, string itemId, string text)
    {
        internal bool Reasoning => reasoning;
        internal string ItemId => itemId;
        internal StringBuilder Text { get; } = new(text);
    }

    private static CodexAppServerOutputItem[] OutputItems(List<OutputItemBuilder> output) =>
        [.. output.Select(item => new CodexAppServerOutputItem(item.Reasoning, item.Text.ToString(), item.ItemId))];

    private static void AppendOutput(
        List<OutputItemBuilder> output,
        bool reasoning,
        string itemId,
        string text)
    {
        if (text.Length == 0) return;
        if (output.Count > 0
            && output[^1] is var last
            && last.Reasoning == reasoning
            && string.Equals(last.ItemId, itemId, StringComparison.Ordinal))
        {
            last.Text.Append(text);
            return;
        }
        output.Add(new(reasoning, itemId, text));
    }

    private static void ReplaceOutput(
        List<OutputItemBuilder> output,
        string itemId,
        string text)
    {
        var index = output.FindIndex(item =>
            !item.Reasoning && string.Equals(item.ItemId, itemId, StringComparison.Ordinal));
        if (index < 0)
        {
            output.Add(new(false, itemId, text));
            return;
        }
        output[index] = new(false, itemId, text);
        for (var candidate = output.Count - 1; candidate > index; candidate--)
        {
            if (!output[candidate].Reasoning
                && string.Equals(output[candidate].ItemId, itemId, StringComparison.Ordinal))
                output.RemoveAt(candidate);
        }
    }

    private static HarnessPartialTurn PartialTurn(
        List<OutputItemBuilder> output)
    {
        var assistant = JoinOutput(output, reasoning: false);
        var reasoning = JoinOutput(output, reasoning: true);
        return new(
            assistant.Length == 0 ? null : assistant,
            reasoning.Length == 0 ? null : reasoning);
    }

    private static string JoinOutput(
        List<OutputItemBuilder> output,
        bool reasoning) => string.Join("\n", output
            .Where(item => item.Reasoning == reasoning)
            .Select(item => item.Text.ToString()));

    private static int BeginBoundedItem(
        StringBuilder content,
        bool hasPreviousItem,
        int accumulatedBytes,
        int maxBytes,
        string label) => hasPreviousItem
        ? AppendBoundedContent(content, "\n", accumulatedBytes, maxBytes, label)
        : accumulatedBytes;

    internal static int AppendBoundedContent(
        StringBuilder content, string? delta, int accumulatedBytes, int maxBytes, string label)
    {
        if (delta is null)
            throw new CodexAppServerProtocolException($"Codex app-server {label} delta was null.");
        if (!TextBounds.IsPersistable(delta))
            throw new CodexAppServerProtocolException($"Codex app-server {label} delta contained invalid text.");
        var deltaBytes = Encoding.UTF8.GetByteCount(delta);
        if (deltaBytes > maxBytes - accumulatedBytes)
            throw new CodexAppServerProtocolException(
                $"Codex app-server {label} content exceeded the {maxBytes}-byte UTF-8 limit.");
        content.Append(delta);
        return accumulatedBytes + deltaBytes;
    }

    internal static int ReplaceBoundedSuffix(
        StringBuilder content, int suffixStartLength, int prefixBytes,
        string? replacement, int maxBytes, string label)
    {
        if (replacement is null)
            throw new CodexAppServerProtocolException($"Codex app-server {label} replacement was null.");
        if (!TextBounds.IsPersistable(replacement))
            throw new CodexAppServerProtocolException($"Codex app-server {label} replacement contained invalid text.");
        var replacementBytes = Encoding.UTF8.GetByteCount(replacement);
        if (replacementBytes > maxBytes - prefixBytes)
            throw new CodexAppServerProtocolException(
                $"Codex app-server {label} content exceeded the {maxBytes}-byte UTF-8 limit.");
        content.Length = suffixStartLength;
        content.Append(replacement);
        return prefixBytes + replacementBytes;
    }

    private static async Task TryRespondErrorAsync(
        CodexAppServerConnection connection,
        CodexAppServerRequest request,
        long code,
        string message)
    {
        try
        {
            await connection.RespondErrorAsync(
                request, code, message, timeout: TimeSpan.FromMilliseconds(250), cancellationToken: CancellationToken.None);
        }
        catch { }
    }

    private static async Task IgnoreCancellationAsync(Task task)
    {
        try { await task; }
        catch (OperationCanceledException) { }
        catch (ChannelClosedException) { }
    }

    private static T Deserialize<T>(JsonElement value, string method)
    {
        try { return value.Deserialize<T>(JsonOptions) ?? throw new JsonException(); }
        catch (JsonException exception)
        {
            throw new CodexAppServerProtocolException($"Codex app-server sent invalid '{method}' parameters.", exception);
        }
    }

    private static void RequireObject(JsonElement value, string label)
    {
        if (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty("type", out var type)
            || type.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(ReadText(type)))
            throw new CodexAppServerProtocolException($"Codex app-server returned an invalid {label}.");
    }

    private static string ReadText(JsonElement value)
    {
        try
        {
            if (value.ValueKind != JsonValueKind.String)
                throw new CodexAppServerProtocolException("Codex app-server returned an invalid text field.");
            var text = value.GetString()!;
            if (!TextBounds.IsPersistable(text))
                throw new CodexAppServerProtocolException("Codex app-server returned invalid Unicode text.");
            return text;
        }
        catch (InvalidOperationException exception) when (exception is not CodexAppServerProtocolException)
        {
            throw new CodexAppServerProtocolException("Codex app-server returned invalid Unicode text.", exception);
        }
    }

    private static CodexAppServerProtocol.TokenUsageBreakdown ValidateTokenUsage(
        CodexAppServerProtocol.TokenUsageBreakdown? usage,
        string label)
    {
        long expectedTotal;
        try
        {
            expectedTotal = usage is null
                ? -1
                : checked(usage.InputTokens + usage.OutputTokens);
        }
        catch (OverflowException exception)
        {
            throw new CodexAppServerProtocolException(
                $"Codex app-server returned overflowing {label} token usage.", exception);
        }
        if (usage is null
            || usage.InputTokens < 0
            || usage.CachedInputTokens < 0
            || usage.CacheWriteInputTokens < 0
            || usage.OutputTokens < 0
            || usage.ReasoningOutputTokens < 0
            || usage.TotalTokens < 0
            || usage.CachedInputTokens > usage.InputTokens
            || usage.CacheWriteInputTokens > usage.InputTokens
            || usage.ReasoningOutputTokens > usage.OutputTokens
            || usage.TotalTokens != expectedTotal)
            throw new CodexAppServerProtocolException(
                $"Codex app-server returned invalid {label} token usage.");
        return usage;
    }

    // Billed usage of one token-usage update: the growth of the thread's cumulative
    // total since the previous update of this turn. A repeated update (the same total,
    // e.g. re-sent with a rate-limit change) adds nothing, so a `last` breakdown is
    // never counted twice. The first update of a turn has no baseline in this turn and
    // contributes its `last`; so does an update whose total went down (a reset).
    internal static CodexAppServerProtocol.TokenUsageBreakdown BilledSince(
        CodexAppServerProtocol.TokenUsageBreakdown? previousTotal,
        CodexAppServerProtocol.TokenUsageBreakdown total,
        CodexAppServerProtocol.TokenUsageBreakdown last)
    {
        if (previousTotal is null) return last;
        var input = total.InputTokens - previousTotal.InputTokens;
        var cached = total.CachedInputTokens - previousTotal.CachedInputTokens;
        var cacheWrite = total.CacheWriteInputTokens - previousTotal.CacheWriteInputTokens;
        var output = total.OutputTokens - previousTotal.OutputTokens;
        var reasoning = total.ReasoningOutputTokens - previousTotal.ReasoningOutputTokens;
        if (input < 0 || cached < 0 || cacheWrite < 0 || output < 0 || reasoning < 0) return last;
        return new(input, cached, cacheWrite, output, reasoning, input + output);
    }

    private static HarnessTurnUsage AccumulateUsage(
        HarnessTurnUsage? accumulated,
        CodexAppServerProtocol.TokenUsageBreakdown billed,
        long contextTokens,
        long? contextMaximumTokens)
    {
        try
        {
            return new(
                checked((accumulated?.PromptTokens ?? 0) + billed.InputTokens),
                checked((accumulated?.CompletionTokens ?? 0) + billed.OutputTokens),
                checked((accumulated?.CachedPromptTokens ?? 0) + billed.CachedInputTokens),
                checked((accumulated?.CacheWritePromptTokens ?? 0) + billed.CacheWriteInputTokens),
                contextMaximumTokens.HasValue ? contextTokens : null,
                contextMaximumTokens);
        }
        catch (OverflowException exception)
        {
            throw new CodexAppServerProtocolException(
                "Codex app-server cumulative token usage overflowed.", exception);
        }
    }

    private static void ValidateScope(string actualThread, string actualTurn, string threadId, string turnId)
    {
        if (!string.Equals(RequireId(actualThread, "thread"), threadId, StringComparison.Ordinal)
            || !string.Equals(RequireId(actualTurn, "turn"), turnId, StringComparison.Ordinal))
            throw new CodexAppServerProtocolException("Codex app-server event scope did not match the active turn.");
    }

    private static string RequireMatchingId(string? actual, string expected, string label)
    {
        var value = RequireId(actual, label);
        if (!string.Equals(value, expected, StringComparison.Ordinal))
            throw new CodexAppServerProtocolException($"Codex app-server {label} ID did not match the request.");
        return value;
    }

    private static string RequireMatchingItemId(string? actual, string expected, string label)
    {
        if (actual is null) return expected;
        return RequireMatchingId(expected, actual, label);
    }

    private static string RequireId(string? value, string label)
    {
        if (string.IsNullOrWhiteSpace(value) || !TextBounds.IsPersistable(value))
            throw new CodexAppServerProtocolException($"Codex app-server {label} ID is missing or invalid.");
        return value;
    }

    private static string RequireBoundedId(string? value, string label, int maxLength)
    {
        var required = RequireId(value, label);
        if (required != required.Trim() || required.Length > maxLength)
            throw new CodexAppServerProtocolException(
                $"Codex app-server {label} ID is missing or invalid.");
        return required;
    }

    private static string RequireNativeCwd(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > FileTools.MaxPathLength
            || !TextBounds.IsPersistable(value) || !Path.IsPathFullyQualified(value))
            throw new CodexAppServerProtocolException("Codex app-server returned an invalid absolute working directory.");
        return value;
    }

    private static async Task TryInterruptAsync(CodexAppServerConnection? connection, string? threadId, string? turnId)
    {
        if (connection is null || threadId is null || turnId is null) return;
        try
        {
            await connection.RequestAsync<CodexAppServerProtocol.TurnInterruptResponse>(
                CodexAppServerProtocol.TurnInterruptMethod,
                new CodexAppServerProtocol.TurnInterruptParams(threadId, turnId),
                TimeSpan.FromMilliseconds(250), CancellationToken.None);
        }
        catch { }
    }
}

internal sealed class CodexContinuationMissingException(Exception? inner = null)
    : CodexAppServerProtocolException("The saved Codex continuation is unavailable.", inner);
