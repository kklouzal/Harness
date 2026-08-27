using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Npgsql;
using NpgsqlTypes;

internal sealed class RunWorker(
    IConfiguration configuration,
    LlamaCppSettings settings,
    LlamaCppContextService providerContextService,
    ProviderAdapterCatalog providerAdapters,
    WorkspaceSettings workspaceSettings,
    IHttpClientFactory httpClientFactory,
    AssistantDeltaBroadcaster deltaBroadcaster,
    RunWorkerWakeSignal wakeSignal,
    RunCancellationCoordinator cancellationCoordinator,
    DatabaseInitializationReadiness readiness,
    MemoryStore memoryStore,
    MemoryWikiStore memoryWikiStore,
    MemoryWriteQueue memoryWriteQueue,
    ToolPairCompactionMaintenance toolPairCompactionMaintenance,
    ExecJobStore execJobStore,
    IRuntimeSettingsAccessor runtimeSettingsAccessor,
    TimeProvider timeProvider,
    ILogger<RunWorker> logger) : BackgroundService
{
    internal const int MaxAssistantContentBytes = 1_048_576;
    internal const int MaxReasoningContentBytes = 1_048_576;
    internal const int MaxAggregateContextContentBytes = 1_048_576;
    internal const int MaxProviderResponseBytes = 1_048_576;
    internal const int MaxProviderRequestBytes = 4_194_304;
    internal const int MaxProviderStreamBytes = 67_108_864;
    internal const int ProviderStreamBytesPerCompletionToken = 512;
    private const int MaxErrorLength = 1_000;
    internal const int MaxTerminalPreambleRetries = 1;
    internal const string TerminalPreambleCorrection =
        "Your previous assistant turn ended with an action preamble but made no tool call. " +
        "Do not announce or promise work without doing it. Use an available tool now to perform the promised " +
        "check, run, inspection, or probe. After the tool result, give a complete answer; do not emit another preamble.";
    private static readonly Regex ActionPreamblePattern = new(
        @"(?ix)(?:^|[.!?]\s+|\n)\s*(?:" +
        @"(?:(?:i(?:['’]m|\s+am)|we(?:['’]re|\s+are))\s+)?" +
        @"(?:checking|running|inspecting|reviewing|verifying|testing|probing|investigating|auditing|examining|validating|looking\s+(?:at|into))\b" +
        @"|(?:i|we)(?:\s+(?:will|am\s+going\s+to|are\s+going\s+to)|['’]ll)\s+" +
        @"(?:check|run|inspect|review|verify|test|probe|investigate|audit|examine|validate|look\s+(?:at|into))\b" +
        @"|let\s+me\s+(?:check|run|inspect|review|verify|test|probe|investigate|audit|examine|validate|look\s+(?:at|into))\b)",
        RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
    private static readonly Regex ActiveExecutionPromisePattern = new(
        @"(?ix)^\s*(?:(?:yes|ok(?:ay)?|sure)\s*(?:[,!:;—–-]\s*)?)?" +
        @"(?:(?:i(?:['’]m|\s+am)|we(?:['’]re|\s+are))\s+)?" +
        @"doing\s+(?:it|that|so)\s+now\s*[.!]?\s*$",
        RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
    private static readonly Regex ExactOutputRequestPattern = new(
        @"(?ix)\b(?:respond|reply|return|output|say)\s+(?:with\s+)?exactly\b|\bverbatim\b|\bexact\s+output\b|\bonly\s+(?:respond|reply|return|output|say)\b",
        RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
    private static readonly TimeSpan IdlePollInterval = TimeSpan.FromSeconds(2);
    private readonly string _connectionString = configuration.GetConnectionString("Postgres")
        ?? throw new InvalidOperationException("Required configuration 'ConnectionStrings:Postgres' is missing or empty.");

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await readiness.WaitAsync(stoppingToken);
            await FailInterruptedRunsAsync(
                _connectionString, stoppingToken, deltaBroadcaster);

            while (!stoppingToken.IsCancellationRequested)
            {
                var claim = await ClaimAsync(_connectionString, stoppingToken);
                if (claim is null)
                {
                    await wakeSignal.WaitAsync(IdlePollInterval, stoppingToken);
                    continue;
                }

                deltaBroadcaster.NotifyDurableStateChanged(
                    claim.OwnerUserId, claim.ConversationId);

                try
                {
                    using var cancellation = cancellationCoordinator.Register(claim.Id, stoppingToken);
                    var providerTurnExecutor = string.Equals(
                        claim.ProviderType, ProviderTypes.Codex, StringComparison.Ordinal)
                        ? providerAdapters.ResolveTurnExecutor(claim.ProviderType)
                        : null;
                    var providerAdapter = providerTurnExecutor is null
                        ? providerAdapters.Resolve(claim.ProviderType)
                        : null;
                    using var client = httpClientFactory.CreateClient(OpenAiChatTransport.HttpClientName);
                    if (!deltaBroadcaster.Start(claim.OwnerUserId, claim.ConversationId, claim.Id))
                    {
                        throw new InvalidOperationException("Assistant delta stream could not start for the active run.");
                    }

                    await ExecuteClaimedRunAsync(
                        _connectionString,
                        settings,
                        workspaceSettings,
                        client,
                        claim,
                        deltaBroadcaster,
                        providerContextService,
                        cancellation.Token,
                        memoryStore,
                        memoryWikiStore,
                        memoryWriteQueue,
                        toolPairCompactionMaintenance,
                        timeProvider.GetUtcNow().UtcDateTime,
                        execJobStore,
                        logger,
                        runtimeSettingsAccessor,
                        providerAdapter,
                        providerTurnExecutor);
                    deltaBroadcaster.NotifyDurableStateChanged(
                        claim.OwnerUserId, claim.ConversationId);
                    deltaBroadcaster.Complete(claim.OwnerUserId, claim.ConversationId, claim.Id);
                }
                catch (OperationCanceledException exception) when (!stoppingToken.IsCancellationRequested)
                {
                    // This is either owner cancellation (already terminal, so the guarded update is a no-op)
                    // or a provider timeout, which must still become failed.
                    await MarkFailedAsync(
                        _connectionString, claim.Id, FailureText(exception, claim.ProviderType), stoppingToken,
                        deltaBroadcaster);
                    deltaBroadcaster.Complete(claim.OwnerUserId, claim.ConversationId, claim.Id);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    await MarkInterruptedDuringShutdownAsync(
                        _connectionString, claim.Id, deltaBroadcaster);
                    return;
                }
                catch (Exception exception)
                {
                    logger.LogWarning(exception, "Run {RunId} failed", claim.Id);
                    await MarkFailedAsync(
                        _connectionString, claim.Id, FailureText(exception, claim.ProviderType), stoppingToken,
                        deltaBroadcaster);
                    deltaBroadcaster.Complete(claim.OwnerUserId, claim.ConversationId, claim.Id);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Normal host shutdown while waiting for work or accessing PostgreSQL.
        }
    }

    internal static async Task FailInterruptedRunsAsync(
        string connectionString,
        CancellationToken cancellationToken = default,
        AssistantDeltaBroadcaster? deltaBroadcaster = null)
    {
        const string sql = """
            UPDATE tool_executions
            SET status = 'execution_failed',
                completed_at = GREATEST(clock_timestamp(), COALESCE(started_at, requested_at)),
                error = CASE status
                    WHEN 'pending' THEN 'Server restarted before this tool began.'
                    ELSE 'Server restarted while this tool was executing.'
                END,
                provider_result_content = CASE
                    WHEN provider_turn_id IS NULL THEN provider_result_content
                    ELSE jsonb_build_object('error', CASE status
                        WHEN 'pending' THEN 'Server restarted before this tool began.'
                        ELSE 'Server restarted while this tool was executing.'
                    END)::text
                END
            WHERE status IN ('pending', 'running')
              AND EXISTS (
                  SELECT 1 FROM runs
                  WHERE runs.id = tool_executions.run_id AND runs.status = 'running');

            UPDATE runs
            SET status = 'failed',
                completed_at = GREATEST(clock_timestamp(), started_at),
                error = 'Server restarted while this run was executing.'
            WHERE status = 'running'
            RETURNING owner_user_id, conversation_id;
            """;

        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        var changed = new List<(Guid OwnerUserId, Guid ConversationId)>();
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (reader.FieldCount == 0 && await reader.NextResultAsync(cancellationToken))
            {
            }
            while (await reader.ReadAsync(cancellationToken))
                changed.Add((reader.GetGuid(0), reader.GetGuid(1)));
        }
        // Each UPDATE statement commits when ExecuteReaderAsync is disposed in autocommit
        // mode, so publish invalidations only after the command reader has closed.
        foreach (var (ownerUserId, conversationId) in changed)
            deltaBroadcaster?.NotifyDurableStateChanged(ownerUserId, conversationId);
    }

    internal static async Task<RunClaim?> ClaimAsync(
        string connectionString,
        CancellationToken cancellationToken = default)
    {
        const string sql = """
            WITH candidate AS (
                SELECT id
                FROM runs
                WHERE status = 'queued'
                ORDER BY created_at, id
                FOR UPDATE SKIP LOCKED
                LIMIT 1
            )
            UPDATE runs AS r
            SET status = 'running', started_at = clock_timestamp()
            FROM candidate
            WHERE r.id = candidate.id
            RETURNING r.id, r.owner_user_id, r.conversation_id, r.provider_id, r.provider_name,
                      r.provider_type, r.provider_base_url, r.provider_model,
                      r.provider_reasoning_effort, r.provider_request_timeout_seconds;
            """;

        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new RunClaim(reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(2),
                reader.GetGuid(3), reader.GetString(4), reader.GetString(5),
                reader.IsDBNull(6) ? null : new Uri(reader.GetString(6)),
                reader.GetString(7), reader.IsDBNull(8) ? null : reader.GetString(8),
                TimeSpan.FromSeconds(reader.GetInt32(9)))
            : null;
    }

    internal static async Task ExecuteClaimedRunAsync(
        string connectionString,
        LlamaCppSettings settings,
        WorkspaceSettings workspaceSettings,
        HttpClient client,
        RunClaim claim,
        AssistantDeltaBroadcaster? deltaBroadcaster = null,
        LlamaCppContextService? providerContextService = null,
        CancellationToken cancellationToken = default,
        MemoryStore? memoryStore = null,
        MemoryWikiStore? memoryWikiStore = null,
        MemoryWriteQueue? memoryWriteQueue = null,
        ToolPairCompactionMaintenance? toolPairCompactionMaintenance = null,
        DateTime? maintenanceAsOf = null,
        ExecJobStore? execJobStore = null,
        ILogger<RunWorker>? logger = null,
        IRuntimeSettingsAccessor? runtimeSettingsAccessor = null,
        IProviderAdapter? providerAdapter = null,
        IProviderTurnExecutor? providerTurnExecutor = null)
    {
        if (toolPairCompactionMaintenance is not null)
        {
            await toolPairCompactionMaintenance.TryMaintainConversationAsync(
                claim.OwnerUserId,
                claim.ConversationId,
                maintenanceAsOf ?? DateTime.UtcNow,
                cancellationToken);
        }
        var context = await LoadContextAsync(connectionString, claim, cancellationToken);
        var provider = new ProviderConfig(
            claim.ProviderId,
            claim.OwnerUserId,
            claim.ProviderName,
            claim.ProviderType,
            claim.ProviderBaseUrl,
            claim.ProviderModel,
            claim.ProviderRequestTimeout,
            Enabled: true,
            DisplayOrder: 0);
        var workspace = workspaceSettings.EnsureAgentWorkspace(context.AgentId);
        var messages = context.Messages;
        if (string.Equals(claim.ProviderType, ProviderTypes.Codex, StringComparison.Ordinal))
        {
            if (providerTurnExecutor is null)
                throw new InvalidOperationException("Codex turn execution is unavailable.");
            await ExecuteCodexTextRunAsync(
                connectionString, claim, provider, providerTurnExecutor, context,
                workspace, deltaBroadcaster, cancellationToken, logger,
                execJobStore, runtimeSettingsAccessor, memoryStore, memoryWikiStore,
                memoryWriteQueue);
            return;
        }
        providerAdapter ??= CreateLegacyTestProviderAdapter(client, providerContextService);
        var providerLabel = ProviderLabel(claim.ProviderType);
        var seenProviderCallIds = new HashSet<string>(StringComparer.Ordinal);
        var toolSequence = 0;
        var runSequence = 1;
        long promptTokens = 0;
        long completionTokens = 0;
        long cachedPromptTokens = 0;
        var cachedUsageKnown = true;
        var usageKnown = true;
        var terminalPreambleRetries = 0;
        var requireToolOnNextTurn = false;

        while (true)
        {
            var toolChoice = requireToolOnNextTurn ? "required" : "auto";
            var maxCompletionTokens = (await providerAdapter.GetAdmissionAsync(
                provider, messages, toolChoice, cancellationToken)).CompletionTokens;
            using var providerTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            providerTimeout.CancelAfter(provider.RequestTimeout);
            void ResetProviderInactivityDeadline(int _) =>
                providerTimeout.CancelAfter(provider.RequestTimeout);
            OpenAiChatStreamParser.ProviderTurn turn;
            try
            {
                turn = await providerAdapter.CompleteChatAsync(
                    provider,
                    messages,
                    maxCompletionTokens,
                    toolChoice,
                    delta =>
                    {
                        deltaBroadcaster?.Publish(claim.OwnerUserId, claim.ConversationId, claim.Id, delta);
                        return ValueTask.CompletedTask;
                    },
                    delta =>
                    {
                        deltaBroadcaster?.PublishReasoning(claim.OwnerUserId, claim.ConversationId, claim.Id, delta);
                        return ValueTask.CompletedTask;
                    },
                    providerTimeout.Token,
                    ResetProviderInactivityDeadline);
                requireToolOnNextTurn = false;
            }
            catch (Exception exception) when (
                exception is OpenAiChatStreamParser.IProviderStreamFailure failure
                && (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested))
            {
                runSequence = await PersistPartialProviderTurnAsync(
                    connectionString, claim, runSequence, failure.PartialTurn, cancellationToken);
                if (usageKnown
                    && exception is OpenAiChatStreamParser.ProviderCompletionLimitException
                    { Usage: { } exhaustedUsage })
                {
                    try
                    {
                        promptTokens = checked(promptTokens + exhaustedUsage.PromptTokens);
                        completionTokens = checked(completionTokens + exhaustedUsage.CompletionTokens);
                        if (cachedUsageKnown && exhaustedUsage.CachedPromptTokens is long cached)
                            cachedPromptTokens = checked(cachedPromptTokens + cached);
                        else
                            cachedUsageKnown = false;
                        _ = checked(promptTokens + completionTokens);
                    }
                    catch (OverflowException overflow)
                    {
                        throw new InvalidOperationException(
                            $"{providerLabel} cumulative token usage overflowed.", overflow);
                    }
                    await PersistUsageAsync(
                        connectionString,
                        claim,
                        promptTokens,
                        completionTokens,
                        cachedUsageKnown ? cachedPromptTokens : null,
                        cancellationToken);
                }
                deltaBroadcaster?.NotifyDurableStateChanged(
                    claim.OwnerUserId, claim.ConversationId);
                throw;
            }
            catch (OperationCanceledException exception) when (
                providerTimeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                throw new ProviderCallTimeoutException(exception);
            }
            if (usageKnown && turn.Usage is not null)
            {
                try
                {
                    promptTokens = checked(promptTokens + turn.Usage.PromptTokens);
                    completionTokens = checked(completionTokens + turn.Usage.CompletionTokens);
                    if (cachedUsageKnown && turn.Usage.CachedPromptTokens is long cached)
                        cachedPromptTokens = checked(cachedPromptTokens + cached);
                    else
                        cachedUsageKnown = false;
                    _ = checked(promptTokens + completionTokens);
                }
                catch (OverflowException exception)
                {
                    throw new InvalidOperationException(
                        $"{providerLabel} cumulative token usage overflowed.", exception);
                }
                await PersistUsageAsync(
                    connectionString,
                    claim,
                    promptTokens,
                    completionTokens,
                    cachedUsageKnown ? cachedPromptTokens : null,
                    cancellationToken);
            }
            else if (usageKnown)
            {
                usageKnown = false;
                await PersistUsageAsync(connectionString, claim, null, null, null, cancellationToken);
            }
            logger?.LogInformation(
                "Run {RunId} provider turn finished with reason {FinishReason} and {ToolCallCount} tool calls",
                claim.Id, turn.FinishReason, turn.ToolCalls.Count);
            if (turn.ToolCalls.Count == 0)
            {
                if (string.IsNullOrWhiteSpace(turn.Content))
                {
                    throw new InvalidOperationException(
                        $"{providerLabel} returned an empty terminal assistant response.");
                }

                if (Encoding.UTF8.GetByteCount(turn.Content) > MaxAssistantContentBytes)
                {
                    throw new InvalidOperationException(
                        $"{providerLabel} assistant content exceeded the {MaxAssistantContentBytes}-byte UTF-8 limit.");
                }

                if (IsToolFreeActionPreamble(turn.Content, messages))
                {
                    const string reason = "tool-free action preamble";
                    if (terminalPreambleRetries >= MaxTerminalPreambleRetries)
                    {
                        throw new InvalidOperationException(
                            $"{providerLabel} repeatedly returned a {reason} after {MaxTerminalPreambleRetries} corrective retry.");
                    }

                    terminalPreambleRetries++;
                    logger?.LogWarning(
                        "Run {RunId} retrying terminal provider turn ({Retry}/{MaxRetries}): {Reason}; finish reason {FinishReason}, tool count {ToolCallCount}",
                        claim.Id, terminalPreambleRetries, MaxTerminalPreambleRetries, reason,
                        turn.FinishReason, turn.ToolCalls.Count);
                    messages.Add(new Dictionary<string, object?>
                    {
                        ["role"] = "assistant",
                        ["content"] = turn.Content
                    });
                    messages.Add(new Dictionary<string, object?>
                    {
                        ["role"] = "user",
                        ["content"] = TerminalPreambleCorrection
                    });
                    requireToolOnNextTurn = true;
                    deltaBroadcaster?.ResetProviderTurn(
                        claim.OwnerUserId, claim.ConversationId, claim.Id);
                    continue;
                }

                if (!string.IsNullOrWhiteSpace(turn.ReasoningContent))
                {
                    await PersistReasoningAsync(
                        connectionString, claim, runSequence++, turn.ReasoningContent, cancellationToken);
                }
                await PersistSuccessAsync(
                    connectionString, claim, runSequence, turn.Content, cancellationToken);
                return;
            }

            foreach (var toolCall in turn.ToolCalls)
            {
                if (!seenProviderCallIds.Add(toolCall.Id))
                {
                    throw new InvalidOperationException(
                        $"{providerLabel} reused duplicate tool-call ID '{Bound(toolCall.Id, 200)}'.");
                }
            }

            var parsedCalls = turn.ToolCalls
                .Select(toolCall => ParseProviderToolCall(toolCall, providerLabel))
                .ToList();
            var acceptedCalls = parsedCalls.Select(parsedCall =>
                parsedCall with { ExecutionId = Guid.NewGuid() }).ToArray();
            var reasoningSequence = !string.IsNullOrWhiteSpace(turn.ReasoningContent)
                ? runSequence++
                : (int?)null;
            var assistantSequence = !string.IsNullOrWhiteSpace(turn.Content)
                ? runSequence++
                : (int?)null;
            var firstToolSequence = toolSequence + 1;
            var firstToolRunSequence = runSequence;
            await PersistAcceptedProviderTurnAsync(
                connectionString, claim, context.AgentId,
                reasoningSequence, turn.ReasoningContent,
                assistantSequence, turn.Content,
                firstToolSequence, firstToolRunSequence, acceptedCalls,
                cancellationToken);
            toolSequence += acceptedCalls.Length;
            runSequence += acceptedCalls.Length;
            deltaBroadcaster?.NotifyDurableStateChanged(
                claim.OwnerUserId, claim.ConversationId);

            messages.Add(new Dictionary<string, object?>
            {
                ["role"] = "assistant",
                ["content"] = turn.Content,
                ["tool_calls"] = turn.ToolCalls.Select(call => new
                {
                    id = call.Id,
                    type = "function",
                    function = new { name = call.Name, arguments = call.ArgumentsJson }
                }).ToArray()
            });

            var toolContext = new ToolExecutionContext(
                connectionString,
                claim,
                context.AgentId,
                workspace,
                execJobStore,
                runtimeSettingsAccessor,
                memoryStore,
                memoryWikiStore,
                memoryWriteQueue,
                deltaBroadcaster);

            for (var callIndex = 0; callIndex < acceptedCalls.Length; callIndex++)
            {
                var parsedCall = acceptedCalls[callIndex];
                if (parsedCall.ArgumentError is not null)
                {
                    messages.Add(ToolResultMessage(
                        parsedCall.Call.ProviderCallId,
                        MalformedToolResultContent(parsedCall.ArgumentError)));
                    deltaBroadcaster?.NotifyDurableStateChanged(
                        claim.OwnerUserId, claim.ConversationId);
                    continue;
                }

                if (IsParallelForegroundExec(parsedCall))
                {
                    var waveEnd = callIndex + 1;
                    while (waveEnd < acceptedCalls.Length
                           && IsParallelForegroundExec(acceptedCalls[waveEnd]))
                        waveEnd++;

                    var wave = acceptedCalls[callIndex..waveEnd];
                    var results = await Task.WhenAll(
                        wave.Select(call => ExecuteAcceptedToolAsync(
                            toolContext, call, cancellationToken)));
                    for (var waveIndex = 0; waveIndex < wave.Length; waveIndex++)
                    {
                        messages.Add(ToolResultMessage(
                            wave[waveIndex].Call.ProviderCallId,
                            results[waveIndex].Content));
                    }

                    callIndex = waveEnd - 1;
                    continue;
                }

                var result = await ExecuteAcceptedToolAsync(
                    toolContext, parsedCall, cancellationToken);
                messages.Add(ToolResultMessage(
                    parsedCall.Call.ProviderCallId, result.Content));
            }

            // The provider-turn transcript and every requested tool execution are durable
            // before the old ephemeral segment is cleared for the follow-up provider call.
            deltaBroadcaster?.ResetProviderTurn(
                claim.OwnerUserId, claim.ConversationId, claim.Id);
        }
    }

    private static async Task ExecuteCodexTextRunAsync(
        string connectionString,
        RunClaim claim,
        ProviderConfig provider,
        IProviderTurnExecutor providerTurnExecutor,
        RunContext context,
        string workspace,
        AssistantDeltaBroadcaster? deltaBroadcaster,
        CancellationToken cancellationToken,
        ILogger<RunWorker>? logger,
        ExecJobStore? execJobStore,
        IRuntimeSettingsAccessor? runtimeSettingsAccessor,
        MemoryStore? memoryStore,
        MemoryWikiStore? memoryWikiStore,
        MemoryWriteQueue? memoryWriteQueue)
    {
        var providerThreadId = context.CodexThreadId;
        var messages = SelectCodexTurnMessages(
            ToProviderTurnMessages(context.Messages),
            context.CurrentRunMessages,
            providerThreadId);
        var terminalPreambleRetries = 0;
        var toolSequence = 0;
        var runSequence = 1;
        var toolContext = new ToolExecutionContext(
            connectionString,
            claim,
            context.AgentId,
            workspace,
            execJobStore,
            runtimeSettingsAccessor,
            memoryStore,
            memoryWikiStore,
            memoryWriteQueue,
            deltaBroadcaster);
        while (true)
        {
            // This UUID groups durable Harness tool rows for one provider turn. It is
            // intentionally distinct from Codex's native text turn ID, which the app-server
            // does not return until after all dynamic callbacks have completed.
            var internalProviderTurnId = Guid.NewGuid();
            using var callbackGate = new SemaphoreSlim(1, 1);
            var result = await providerTurnExecutor.ExecuteTurnAsync(
                provider,
                new ProviderTurnRequest(
                    messages,
                    provider.Model,
                    providerThreadId,
                    Tools: LlamaCppRequestBuilder.ProviderTurnTools,
                    ReasoningEffort: claim.ProviderReasoningEffort,
                    ToolCallback: async (call, callbackCancellationToken) =>
                    {
                        await callbackGate.WaitAsync(callbackCancellationToken);
                        try
                        {
                            var parsedCall = ParseProviderToolCall(call, "Codex") with
                            {
                                ExecutionId = Guid.NewGuid()
                            };
                            await PersistAcceptedProviderTurnAsync(
                                connectionString, claim, context.AgentId,
                                null, null, null, null,
                                toolSequence + 1, runSequence, [parsedCall],
                                callbackCancellationToken,
                                internalProviderTurnId);
                            toolSequence++;
                            runSequence++;
                            deltaBroadcaster?.NotifyDurableStateChanged(
                                claim.OwnerUserId, claim.ConversationId);

                            if (parsedCall.ArgumentError is not null)
                            {
                                return new ProviderTurnToolResult(
                                    MalformedToolResultContent(parsedCall.ArgumentError),
                                    Success: false);
                            }

                            var toolResult = await ExecuteAcceptedToolAsync(
                                toolContext, parsedCall, callbackCancellationToken);
                            return new ProviderTurnToolResult(
                                toolResult.Content, toolResult.Success);
                        }
                        finally
                        {
                            callbackGate.Release();
                        }
                    },
                    ContentDeltaCallback: delta =>
                    {
                        deltaBroadcaster?.Publish(
                            claim.OwnerUserId, claim.ConversationId, claim.Id, delta);
                        return ValueTask.CompletedTask;
                    },
                    ReasoningDeltaCallback: delta =>
                    {
                        deltaBroadcaster?.PublishReasoning(
                            claim.OwnerUserId, claim.ConversationId, claim.Id, delta);
                        return ValueTask.CompletedTask;
                    },
                    WorkingDirectory: workspace),
                cancellationToken);

            providerThreadId = RequireNativeProviderId(result.ProviderThreadId, "thread");
            var providerTurnId = RequireNativeProviderId(result.ProviderTurnId, "turn");
            if (result.ToolCalls.Count != 0)
                throw new InvalidOperationException(
                    "Codex returned deferred tool calls instead of executing configured dynamic tools.");
            if (string.IsNullOrWhiteSpace(result.AssistantContent))
                throw new InvalidOperationException("Codex returned an empty terminal assistant response.");
            if (Encoding.UTF8.GetByteCount(result.AssistantContent) > MaxAssistantContentBytes)
                throw new InvalidOperationException(
                    $"Codex assistant content exceeded the {MaxAssistantContentBytes}-byte UTF-8 limit.");
            if (result.ReasoningContent is { Length: > 0 } reasoning
                && Encoding.UTF8.GetByteCount(reasoning) > MaxReasoningContentBytes)
                throw new InvalidOperationException(
                    $"Codex reasoning content exceeded the {MaxReasoningContentBytes}-byte UTF-8 limit.");

            if (IsToolFreeActionPreamble(
                    result.AssistantContent,
                    context.Messages))
            {
                if (terminalPreambleRetries >= MaxTerminalPreambleRetries)
                    throw new InvalidOperationException(
                        $"Codex repeatedly returned a tool-free action preamble after {MaxTerminalPreambleRetries} corrective retry.");
                terminalPreambleRetries++;
                logger?.LogWarning(
                    "Run {RunId} retrying Codex terminal turn ({Retry}/{MaxRetries}) after a tool-free action preamble",
                    claim.Id, terminalPreambleRetries, MaxTerminalPreambleRetries);
                messages = CodexCorrectiveRetryMessages();
                context.Messages.Add(new Dictionary<string, object?>
                {
                    ["role"] = "assistant", ["content"] = result.AssistantContent
                });
                context.Messages.Add(new Dictionary<string, object?>
                {
                    ["role"] = "user", ["content"] = TerminalPreambleCorrection
                });
                deltaBroadcaster?.ResetProviderTurn(
                    claim.OwnerUserId, claim.ConversationId, claim.Id);
                continue;
            }

            await PersistCodexSuccessAsync(
                connectionString, claim, providerThreadId, providerTurnId,
                runSequence, result.ReasoningContent, result.AssistantContent,
                cancellationToken);
            return;
        }
    }

    private static ParsedToolCall ParseProviderToolCall(
        OpenAiChatStreamParser.ProviderToolCall call,
        string providerLabel) =>
        ParseProviderToolCall(
            new ToolCall(call.Id, call.Name, call.ArgumentsJson), providerLabel);

    private static ParsedToolCall ParseProviderToolCall(
        ProviderTurnToolCall call,
        string providerLabel) =>
        ParseProviderToolCall(
            new ToolCall(call.ProviderCallId, call.Name, call.Arguments.GetRawText()),
            providerLabel);

    private static ParsedToolCall ParseProviderToolCall(
        ToolCall call,
        string providerLabel)
    {
        if (call.Name == ExecTool.Name)
        {
            return ExecTool.TryParseArguments(
                call.ArgumentsJson,
                out var command,
                out var background,
                out var parallel,
                out var timeoutSeconds,
                out var error)
                ? new ParsedToolCall(
                    call, command!, null, null, null, null, null,
                    Background: background, Parallel: parallel,
                    TimeoutSeconds: timeoutSeconds)
                : Malformed(error);
        }
        if (call.Name == ExecStatusTool.Name)
        {
            return ExecStatusTool.TryParseArguments(
                call.ArgumentsJson, out var jobId, out var error)
                ? new ParsedToolCall(
                    call, null, null, null, null, null, null,
                    ExecStatusJobId: jobId)
                : Malformed(error);
        }
        if (call.Name == ExecCancelTool.Name)
        {
            return ExecCancelTool.TryParseArguments(
                call.ArgumentsJson, out var jobId, out var error)
                ? new ParsedToolCall(
                    call, null, null, null, null, null, null,
                    ExecCancelJobId: jobId)
                : Malformed(error);
        }
        if (call.Name == FileTools.ReadName)
        {
            return FileTools.TryParseReadArguments(
                call.ArgumentsJson, out var arguments, out var error)
                ? new ParsedToolCall(call, null, arguments, null, null, null, null)
                : Malformed(error);
        }
        if (call.Name == FileTools.EditName)
        {
            return FileTools.TryParseEditArguments(
                call.ArgumentsJson, out var arguments, out var error)
                ? new ParsedToolCall(call, null, null, arguments, null, null, null)
                : Malformed(error);
        }
        if (call.Name == FileTools.CreateName)
        {
            return FileTools.TryParseCreateArguments(
                call.ArgumentsJson, out var arguments, out var error)
                ? new ParsedToolCall(
                    call, null, null, null, null, null, null,
                    CreateFile: arguments)
                : Malformed(error);
        }
        if (call.Name == MemoryTools.SearchName)
        {
            return MemoryTools.TryParseSearchArguments(
                call.ArgumentsJson, out var arguments, out var error)
                ? new ParsedToolCall(call, null, null, null, arguments, null, null)
                : Malformed(error);
        }
        if (call.Name == MemoryTools.GetName)
        {
            return MemoryTools.TryParseGetArguments(
                call.ArgumentsJson, out var arguments, out var error)
                ? new ParsedToolCall(call, null, null, null, null, arguments, null)
                : Malformed(error);
        }
        if (call.Name == MemoryTools.WriteName)
        {
            return MemoryTools.TryParseWriteArguments(
                call.ArgumentsJson, out var arguments, out var error)
                ? new ParsedToolCall(call, null, null, null, null, null, arguments)
                : Malformed(error);
        }
        return Malformed(
            $"{providerLabel} requested unknown tool '{Bound(call.Name, 100)}'.");

        ParsedToolCall Malformed(string? error) =>
            new(call, null, null, null, null, null, null,
                ArgumentError: error ?? "Tool arguments were invalid.");
    }

    private static async Task<ExecutedToolResult> ExecuteAcceptedToolAsync(
        ToolExecutionContext context,
        ParsedToolCall call,
        CancellationToken cancellationToken)
    {
        await PersistToolStartedAsync(
            context.ConnectionString, context.Claim, call.ExecutionId, cancellationToken);
        context.DeltaBroadcaster?.NotifyDurableStateChanged(
            context.Claim.OwnerUserId, context.Claim.ConversationId);

        try
        {
            string content;
            string status;
            string? error;

            if (call.Command is not null && call.Background)
            {
                if (context.ExecJobStore is null)
                    throw new InvalidOperationException("Background exec storage is unavailable.");
                var jobId = await PersistBackgroundExecQueuedAsync(
                    context.ConnectionString,
                    context.Claim,
                    context.AgentId,
                    call.ExecutionId,
                    call.Command,
                    call.TimeoutSeconds,
                    context.ExecJobStore,
                    context.RuntimeSettingsAccessor,
                    cancellationToken);
                content = JsonSerializer.Serialize(new
                {
                    status = "queued", background = true, job_id = jobId
                });
                context.ExecJobStore.NotifyQueued(
                    context.Claim.OwnerUserId, context.Claim.ConversationId);
                context.DeltaBroadcaster?.NotifyDurableStateChanged(
                    context.Claim.OwnerUserId, context.Claim.ConversationId);
                return new(content, Success: true);
            }

            if (call.Command is not null)
            {
                var timeoutSeconds = call.TimeoutSeconds
                    ?? (context.RuntimeSettingsAccessor is null
                        ? RuntimeSettingsDefaults.DefaultForegroundExecTimeoutSeconds
                        : (await context.RuntimeSettingsAccessor.GetAsync(cancellationToken))
                            .ForegroundExecTimeoutSeconds);
                var result = await ExecTool.ExecuteAsync(
                    call.Command,
                    context.Workspace,
                    TimeSpan.FromSeconds(timeoutSeconds),
                    cancellationToken: cancellationToken,
                    executionId: call.ExecutionId);
                content = ProviderToolResultContent(result);
                EnsureProviderToolResultBound(content);
                await PersistToolCompletedAsync(
                    context.ConnectionString,
                    context.Claim,
                    call.ExecutionId,
                    result,
                    content,
                    cancellationToken);
                NotifyChanged();
                return new(content, result.Status == "succeeded");
            }

            if (call.ExecStatusJobId is Guid statusJobId)
            {
                if (context.ExecJobStore is null)
                    throw new InvalidOperationException("Background exec storage is unavailable.");
                var payload = await context.ExecJobStore.GetProviderPayloadAsync(
                    context.Claim.OwnerUserId,
                    context.Claim.ConversationId,
                    statusJobId,
                    cancellationToken);
                content = JsonSerializer.Serialize(payload);
                status = "succeeded";
                error = null;
            }
            else if (call.ExecCancelJobId is Guid cancelJobId)
            {
                if (context.ExecJobStore is null)
                    throw new InvalidOperationException("Background exec storage is unavailable.");
                var cancellation = await context.ExecJobStore.CancelAsync(
                    context.Claim.OwnerUserId,
                    context.Claim.ConversationId,
                    cancelJobId,
                    cancellationToken);
                var payload = cancellation.Cancelled
                    ? new { job_id = cancelJobId, status = cancellation.Status, error = (string?)null }
                    : cancellation.Found
                        ? new { job_id = cancelJobId, status = cancellation.Status,
                            error = (string?)"Background exec job is already terminal." }
                        : new { job_id = cancelJobId, status = cancellation.Status,
                            error = (string?)"Background exec job was not found in this conversation." };
                content = JsonSerializer.Serialize(payload);
                status = "succeeded";
                error = null;
            }
            else if (call.ReadFile is not null)
            {
                var result = await FileTools.ReadAsync(
                    call.ReadFile, context.Workspace, cancellationToken);
                content = FileTools.ProviderContent(result);
                status = result.Outcome is "success" ? "succeeded" : "execution_failed";
                error = result.Outcome is "success" ? null : result.Error ?? result.Code;
            }
            else if (call.EditFile is not null)
            {
                var result = await FileTools.EditAsync(
                    call.EditFile, context.Workspace, cancellationToken);
                content = FileTools.ProviderContent(result);
                status = result.Outcome is "success" or "noop"
                    ? "succeeded"
                    : "execution_failed";
                error = status == "succeeded" ? null : result.Error ?? result.Code;
            }
            else if (call.CreateFile is not null)
            {
                var result = await FileTools.CreateAsync(
                    call.CreateFile, context.Workspace, cancellationToken);
                content = FileTools.ProviderContent(result);
                status = result.Outcome is "success" ? "succeeded" : "execution_failed";
                error = result.Outcome is "success" ? null : result.Error ?? result.Code;
            }
            else if (call.Search is not null)
            {
                if (context.MemoryStore is null || context.MemoryWikiStore is null)
                    throw new InvalidOperationException("Memory tools are unavailable for this run.");
                var wikiResults = await context.MemoryWikiStore.SearchAsync(
                    context.Claim.OwnerUserId,
                    context.AgentId,
                    call.Search.Query,
                    call.Search.Limit,
                    cancellationToken);
                var remaining = Math.Max(0, call.Search.Limit - wikiResults.Count);
                var messageResults = remaining == 0
                    ? []
                    : await context.MemoryStore.SearchAsync(
                        context.Claim.OwnerUserId,
                        context.AgentId,
                        call.Search.Query,
                        remaining,
                        cancellationToken);
                content = JsonSerializer.Serialize(new
                {
                    results = wikiResults.Select(result => (object)new
                    {
                        id = MemoryTools.StableId("wiki", result.Id),
                        source = "wiki",
                        path = result.Path,
                        title = result.Title,
                        updatedAt = result.UpdatedAt,
                        snippet = result.Snippet
                    }).Concat(messageResults.Select(result => (object)new
                    {
                        id = MemoryTools.StableId("message", result.Id),
                        source = "message",
                        conversationId = result.ConversationId,
                        role = result.Role,
                        score = Math.Round(result.Score, 6),
                        createdAt = result.CreatedAt,
                        snippet = result.Content.Length <= 500
                            ? result.Content
                            : result.Content[..500]
                    }))
                });
                status = "succeeded";
                error = null;
            }
            else if (call.Get is not null)
            {
                if (context.MemoryStore is null)
                    throw new InvalidOperationException("Memory tools are unavailable for this run.");
                var page = call.Get.Source == "wiki" && context.MemoryWikiStore is not null
                    ? await context.MemoryWikiStore.GetByIdAsync(
                        context.Claim.OwnerUserId,
                        context.AgentId,
                        call.Get.Id,
                        cancellationToken)
                    : null;
                var result = call.Get.Source == "message"
                    ? await context.MemoryStore.GetAsync(
                        context.Claim.OwnerUserId,
                        context.AgentId,
                        call.Get.Id,
                        cancellationToken)
                    : null;
                content = JsonSerializer.Serialize(page is not null
                    ? new
                    {
                        found = true,
                        memory = (object?)new
                        {
                            id = MemoryTools.StableId("wiki", page.Id),
                            source = "wiki",
                            path = page.Path,
                            title = page.Title,
                            content = page.Markdown,
                            createdAt = page.CreatedAt,
                            updatedAt = page.UpdatedAt
                        }
                    }
                    : result is null
                        ? new { found = false, memory = (object?)null }
                        : new
                        {
                            found = true,
                            memory = (object?)new
                            {
                                id = MemoryTools.StableId("message", result.Id),
                                source = "message",
                                conversationId = result.ConversationId,
                                sourceMessageId = result.SourceMessageId,
                                role = result.Role,
                                content = result.Content,
                                createdAt = result.CreatedAt
                            }
                        });
                status = "succeeded";
                error = null;
            }
            else if (call.Write is not null)
            {
                if (context.MemoryWriteQueue is null)
                    throw new InvalidOperationException("Memory writes are unavailable for this run.");
                var queued = await context.MemoryWriteQueue.EnqueueAsync(
                    context.Claim.OwnerUserId,
                    context.AgentId,
                    call.Write.Content,
                    cancellationToken);
                content = JsonSerializer.Serialize(new
                {
                    queued = true,
                    candidateId = queued.Id,
                    queuedAt = queued.CreatedAt
                });
                status = "succeeded";
                error = null;
            }
            else
            {
                throw new InvalidOperationException("Tool request was not parsed.");
            }

            EnsureProviderToolResultBound(content);
            await PersistStructuredToolCompletedAsync(
                context.ConnectionString,
                context.Claim,
                call.ExecutionId,
                content,
                status,
                error,
                cancellationToken);
            NotifyChanged();
            return new(content, status == "succeeded");
        }
        catch (OperationCanceledException)
        {
            await TryPersistCancelledToolAsync(context, call.ExecutionId);
            throw;
        }
        catch (Exception exception)
        {
            var failure = new ExecTool.ExecResult(
                "execution_failed", "", "", null,
                Bound(exception.Message, ExecTool.MaxErrorLength));
            var content = ProviderToolResultContent(failure);
            await PersistStructuredToolCompletedAsync(
                context.ConnectionString,
                context.Claim,
                call.ExecutionId,
                content,
                failure.Status,
                failure.Error,
                cancellationToken);
            NotifyChanged();
            return new(content, Success: false);
        }

        void NotifyChanged() =>
            context.DeltaBroadcaster?.NotifyDurableStateChanged(
                context.Claim.OwnerUserId, context.Claim.ConversationId);
    }

    private static async Task TryPersistCancelledToolAsync(
        ToolExecutionContext context,
        Guid executionId)
    {
        const string error = "Tool execution was cancelled.";
        try
        {
            using var persistenceTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await PersistStructuredToolCompletedAsync(
                context.ConnectionString,
                context.Claim,
                executionId,
                MalformedToolResultContent(error),
                "execution_failed",
                error,
                persistenceTimeout.Token);
            context.DeltaBroadcaster?.NotifyDurableStateChanged(
                context.Claim.OwnerUserId, context.Claim.ConversationId);
        }
        catch
        {
            // Owner cancellation may already have made the run/tool terminal. Preserve the
            // original cancellation; startup/run recovery remains the fallback for a live row.
        }
    }

    private static Dictionary<string, object?> ToolResultMessage(
        string providerCallId,
        string content) =>
        new()
        {
            ["role"] = "tool",
            ["tool_call_id"] = providerCallId,
            ["content"] = content
        };

    private static string MalformedToolResultContent(string error) =>
        JsonSerializer.Serialize(new
        {
            error = Bound(error, ExecTool.MaxErrorLength)
        });

    private static void EnsureProviderToolResultBound(string content)
    {
        if (Encoding.UTF8.GetByteCount(content) > MaxProviderResponseBytes)
            throw new InvalidOperationException("Tool result exceeded the 1 MiB payload limit.");
    }

    internal static List<ProviderTurnMessage> ToProviderTurnMessages(
        IReadOnlyList<object> messages)
    {
        ArgumentNullException.ThrowIfNull(messages);
        var result = new List<ProviderTurnMessage>(messages.Count);
        foreach (var message in messages)
        {
            var element = JsonSerializer.SerializeToElement(message);
            if (element.ValueKind != JsonValueKind.Object
                || !element.TryGetProperty("role", out var roleElement)
                || roleElement.ValueKind != JsonValueKind.String
                || string.IsNullOrWhiteSpace(roleElement.GetString()))
                throw new InvalidOperationException("Durable provider message omitted a valid role.");
            var role = roleElement.GetString()!;
            string? content = null;
            if (element.TryGetProperty("content", out var contentElement)
                && contentElement.ValueKind != JsonValueKind.Null)
            {
                if (contentElement.ValueKind != JsonValueKind.String)
                    throw new InvalidOperationException("Durable provider message content was not text.");
                content = contentElement.GetString();
            }
            string? providerToolCallId = null;
            if (element.TryGetProperty("tool_call_id", out var callIdElement))
            {
                if (callIdElement.ValueKind != JsonValueKind.String
                    || string.IsNullOrWhiteSpace(callIdElement.GetString()))
                    throw new InvalidOperationException("Durable tool result omitted a valid provider call ID.");
                providerToolCallId = callIdElement.GetString();
            }
            IReadOnlyList<ProviderTurnToolCall>? toolCalls = null;
            if (element.TryGetProperty("tool_calls", out var callsElement))
            {
                if (callsElement.ValueKind != JsonValueKind.Array)
                    throw new InvalidOperationException("Durable provider tool calls were not an array.");
                toolCalls = callsElement.EnumerateArray().Select(call =>
                {
                    var id = call.GetProperty("id").GetString();
                    var function = call.GetProperty("function");
                    var name = function.GetProperty("name").GetString();
                    var argumentsJson = function.GetProperty("arguments").GetString();
                    if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(name)
                        || string.IsNullOrWhiteSpace(argumentsJson))
                        throw new InvalidOperationException("Durable provider tool call was incomplete.");
                    using var arguments = JsonDocument.Parse(argumentsJson);
                    return new ProviderTurnToolCall(id, name, arguments.RootElement.Clone());
                }).ToArray();
            }
            result.Add(new ProviderTurnMessage(role, content, providerToolCallId, toolCalls));
        }
        return result;
    }

    private static string RequireNativeProviderId(string? value, string label)
    {
        if (string.IsNullOrWhiteSpace(value) || value != value.Trim() || value.Length > 500)
            throw new InvalidOperationException($"Codex returned an invalid native {label} ID.");
        return value;
    }

    private static async Task PersistCodexSuccessAsync(
        string connectionString,
        RunClaim claim,
        string codexThreadId,
        string codexTurnId,
        int firstOutputRunSequence,
        string? reasoningContent,
        string assistantContent,
        CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using (var command = new NpgsqlCommand("""
            SELECT c.codex_thread_id
            FROM runs r
            INNER JOIN conversations c
              ON c.id = r.conversation_id AND c.owner_user_id = r.owner_user_id
            WHERE r.id = @run_id AND r.owner_user_id = @owner_user_id
              AND r.conversation_id = @conversation_id AND r.status = 'running'
              AND r.provider_type = 'codex'
            FOR UPDATE OF r, c;
            """, connection, transaction))
        {
            AddActiveRunParameters(command, claim);
            var existing = await command.ExecuteScalarAsync(cancellationToken);
            if (existing is null && !await ActiveCodexRunExistsAsync(
                    connection, transaction, claim, cancellationToken))
                throw new InvalidOperationException(
                    "Codex run was no longer active while saving its native IDs.");
            if (existing is string existingThreadId
                && !string.Equals(existingThreadId, codexThreadId, StringComparison.Ordinal))
                throw new InvalidOperationException(
                    "Codex native thread ID did not match the conversation's durable thread.");
        }

        await using (var command = new NpgsqlCommand("""
            UPDATE conversations c
            SET codex_thread_id = @thread_id
            FROM runs r
            WHERE r.id = @run_id AND r.owner_user_id = @owner_user_id
              AND r.conversation_id = @conversation_id AND r.status = 'running'
              AND r.provider_type = 'codex'
              AND c.id = r.conversation_id AND c.owner_user_id = r.owner_user_id
              AND (c.codex_thread_id IS NULL OR c.codex_thread_id = @thread_id);

            UPDATE runs
            SET codex_thread_id = @thread_id, codex_turn_id = @turn_id
            WHERE id = @run_id AND owner_user_id = @owner_user_id
              AND conversation_id = @conversation_id AND status = 'running'
              AND provider_type = 'codex';
            """, connection, transaction))
        {
            AddActiveRunParameters(command, claim);
            command.Parameters.AddWithValue("thread_id", codexThreadId);
            command.Parameters.AddWithValue("turn_id", codexTurnId);
            if (await command.ExecuteNonQueryAsync(cancellationToken) != 2)
                throw new InvalidOperationException(
                    "Codex native IDs could not be saved for the active run.");
        }

        var runSequence = firstOutputRunSequence;
        if (!string.IsNullOrWhiteSpace(reasoningContent))
        {
            await InsertCodexOutputAsync(
                connection, transaction, claim, runSequence++, reasoningContent,
                reasoning: true, cancellationToken);
        }
        await InsertCodexOutputAsync(
            connection, transaction, claim, runSequence, assistantContent,
            reasoning: false, cancellationToken);

        await using (var command = new NpgsqlCommand("""
            UPDATE runs SET status = 'succeeded',
                completed_at = GREATEST(clock_timestamp(), started_at), error = NULL
            WHERE id = @run_id AND owner_user_id = @owner_user_id
              AND conversation_id = @conversation_id AND status = 'running';
            """, connection, transaction))
        {
            AddActiveRunParameters(command, claim);
            if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
                throw new InvalidOperationException("Codex run was no longer active while completing it.");
        }
        await transaction.CommitAsync(cancellationToken);
    }

    private static async Task<bool> ActiveCodexRunExistsAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        RunClaim claim,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            SELECT EXISTS (
                SELECT 1 FROM runs
                WHERE id = @run_id AND owner_user_id = @owner_user_id
                  AND conversation_id = @conversation_id AND status = 'running'
                  AND provider_type = 'codex');
            """, connection, transaction);
        AddActiveRunParameters(command, claim);
        return (bool)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    private static async Task InsertCodexOutputAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        RunClaim claim,
        int runSequence,
        string content,
        bool reasoning,
        CancellationToken cancellationToken)
    {
        var sql = reasoning
            ? """
              INSERT INTO reasoning_messages (
                  id, owner_user_id, conversation_id, run_id, run_sequence, content)
              SELECT @id, owner_user_id, conversation_id, id, @run_sequence, @content
              FROM runs WHERE id = @run_id AND owner_user_id = @owner_user_id
                AND conversation_id = @conversation_id AND status = 'running';
              """
            : """
              INSERT INTO messages (
                  id, owner_user_id, conversation_id, run_id, run_sequence, role, content)
              SELECT @id, owner_user_id, conversation_id, id, @run_sequence, 'assistant', @content
              FROM runs WHERE id = @run_id AND owner_user_id = @owner_user_id
                AND conversation_id = @conversation_id AND status = 'running';
              """;
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("id", Guid.NewGuid());
        command.Parameters.AddWithValue("run_sequence", runSequence);
        command.Parameters.AddWithValue("content", content);
        AddActiveRunParameters(command, claim);
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
            throw new InvalidOperationException("Codex run was no longer active while saving output.");
    }

    internal static int CalculateProviderStreamByteLimit(int maxCompletionTokens)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxCompletionTokens);
        var calculated = OpenAiChatStreamParser.DefaultMaxStreamBytes
            + (long)maxCompletionTokens * ProviderStreamBytesPerCompletionToken;
        return (int)Math.Min(calculated, MaxProviderStreamBytes);
    }

    private static IProviderAdapter CreateLegacyTestProviderAdapter(
        HttpClient client,
        LlamaCppContextService? providerContextService)
    {
        if (providerContextService is null)
        {
            throw new InvalidOperationException(
                "Provider context admission is required before chat generation.");
        }

        var factory = new FixedHttpClientFactory(client);
        return new LlamaCppProviderAdapter(
            providerContextService,
            new ProviderStatusProbe(factory),
            new OpenAiChatTransport(factory));
    }

    internal static bool IsToolFreeActionPreamble(
        string content,
        IReadOnlyList<object> messages)
    {
        var trimmed = content.Trim();
        if (trimmed.Length == 0 || trimmed.Length > 600)
            return false;

        var lastUserContent = messages
            .OfType<IReadOnlyDictionary<string, object?>>()
            .Where(message => string.Equals(message.GetValueOrDefault("role") as string, "user", StringComparison.Ordinal))
            .Select(message => message.GetValueOrDefault("content") as string)
            .LastOrDefault(value => value is not null);
        if (lastUserContent is not null && ExactOutputRequestPattern.IsMatch(lastUserContent))
            return false;

        if (ActiveExecutionPromisePattern.IsMatch(trimmed))
            return true;

        var match = ActionPreamblePattern.Match(trimmed);
        if (!match.Success)
            return false;

        var promisedAction = trimmed[match.Index..];
        var wordCount = Regex.Matches(promisedAction, @"\b[\p{L}\p{N}_'-]+\b").Count;
        return promisedAction.EndsWith(':')
            || promisedAction.EndsWith("...", StringComparison.Ordinal)
            || Regex.IsMatch(promisedAction, @"(?i)\b(?:now|next|first|shortly)\s*[.!:]?$")
            || wordCount <= 24;
    }

    internal static async Task MarkFailedAsync(
        string connectionString,
        Guid runId,
        string error,
        CancellationToken cancellationToken = default,
        AssistantDeltaBroadcaster? deltaBroadcaster = null)
    {
        const string sql = """
            UPDATE tool_executions
            SET status = 'execution_failed',
                completed_at = GREATEST(clock_timestamp(), COALESCE(started_at, requested_at)),
                error = CASE status
                    WHEN 'pending' THEN 'Run failed before this tool began.'
                    ELSE 'Run failed while this tool was executing.'
                END,
                provider_result_content = CASE
                    WHEN provider_turn_id IS NULL THEN provider_result_content
                    ELSE jsonb_build_object('error', CASE status
                        WHEN 'pending' THEN 'Run failed before this tool began.'
                        ELSE 'Run failed while this tool was executing.'
                    END)::text
                END
            WHERE run_id = @id AND status IN ('pending', 'running')
              AND EXISTS (SELECT 1 FROM runs WHERE runs.id = @id AND runs.status = 'running');

            UPDATE runs
            SET status = 'failed', completed_at = GREATEST(clock_timestamp(), started_at), error = @error
            WHERE id = @id AND status = 'running'
            RETURNING owner_user_id, conversation_id;
            """;

        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("id", runId);
        command.Parameters.AddWithValue("error", Bound(error, MaxErrorLength));
        Guid? ownerUserId = null;
        Guid? conversationId = null;
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (reader.FieldCount == 0 && await reader.NextResultAsync(cancellationToken))
            {
            }
            if (await reader.ReadAsync(cancellationToken))
            {
                ownerUserId = reader.GetGuid(0);
                conversationId = reader.GetGuid(1);
            }
        }
        await transaction.CommitAsync(cancellationToken);
        // The invalidation is deliberately after CommitAsync: an SSE reload must never
        // observe an event before the terminal state represented by that event is visible.
        if (ownerUserId is Guid owner && conversationId is Guid conversation)
            deltaBroadcaster?.NotifyDurableStateChanged(owner, conversation);
    }

    private async Task MarkInterruptedDuringShutdownAsync(
        string connectionString,
        Guid runId,
        AssistantDeltaBroadcaster deltaBroadcaster)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await MarkFailedAsync(
                connectionString,
                runId,
                "Server stopped while this run was executing.",
                timeout.Token,
                deltaBroadcaster);
        }
        catch (Exception exception)
        {
            logger.LogWarning(
                exception,
                "Could not mark interrupted run {RunId} failed during shutdown; startup recovery will retry",
                runId);
        }
    }

    private static async Task<RunContext> LoadContextAsync(
        string connectionString,
        RunClaim claim,
        CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT a.id, a.system_prompt, c.codex_thread_id
            FROM runs r
            INNER JOIN conversations c
                ON c.id = r.conversation_id AND c.owner_user_id = r.owner_user_id
            INNER JOIN agents a
                ON a.id = c.agent_id AND a.owner_user_id = c.owner_user_id
            WHERE r.id = @run_id
              AND r.owner_user_id = @owner_user_id
              AND r.conversation_id = @conversation_id
              AND r.status = 'running';

            SELECT m.id, m.run_id, m.run_sequence, m.role, m.content, m.created_at
            FROM messages m
            INNER JOIN runs r ON r.conversation_id = m.conversation_id
            WHERE r.id = @run_id
              AND r.owner_user_id = @owner_user_id
              AND r.status = 'running'
            ORDER BY m.created_at, m.id;

            SELECT te.id, te.run_id, te.run_sequence, te.provider_call_id,
                   te.provider_tool_name, te.provider_arguments_json,
                   te.provider_result_content, te.provider_pair_summary,
                   te.provider_turn_id,
                   te.assistant_message_id, te.requested_at
            FROM tool_executions te
            INNER JOIN runs active_run ON active_run.conversation_id = te.conversation_id
            WHERE active_run.id = @run_id
              AND active_run.owner_user_id = @owner_user_id
              AND active_run.status = 'running'
              AND te.status NOT IN ('pending', 'running')
              AND te.provider_tool_name IS NOT NULL
              AND (te.provider_arguments_json IS NOT NULL OR te.raw_payload_retired_at IS NOT NULL)
              AND (te.provider_result_content IS NOT NULL OR te.provider_pair_summary IS NOT NULL)
              AND te.provider_turn_id IS NOT NULL
            ORDER BY te.requested_at, te.id;
            """;

        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("run_id", claim.Id);
        command.Parameters.AddWithValue("owner_user_id", claim.OwnerUserId);
        command.Parameters.AddWithValue("conversation_id", claim.ConversationId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            throw new InvalidOperationException("Claimed run context was not found.");
        }

        var agentId = reader.GetGuid(0);
        var systemPrompt = reader.GetString(1);
        var codexThreadId = reader.IsDBNull(2) ? null : reader.GetString(2);
        var durableMessages = new List<LlamaCppRequestBuilder.DurableMessage>();
        await reader.NextResultAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            durableMessages.Add(new LlamaCppRequestBuilder.DurableMessage(
                reader.GetGuid(0),
                reader.IsDBNull(1) ? null : reader.GetGuid(1),
                reader.IsDBNull(2) ? null : reader.GetInt32(2),
                reader.GetString(3),
                reader.GetString(4),
                reader.GetDateTime(5)));
        }

        var durableTools = new List<LlamaCppRequestBuilder.DurableToolExecution>();
        await reader.NextResultAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var pairSummary = reader.IsDBNull(7) ? null : reader.GetString(7);
            durableTools.Add(new LlamaCppRequestBuilder.DurableToolExecution(
                reader.GetGuid(0),
                reader.GetGuid(1),
                reader.GetInt32(2),
                reader.GetString(3),
                reader.GetString(4),
                pairSummary is not null
                    ? ToolPairCompactionMaintenance.SummaryDerivedArguments(pairSummary)
                    : reader.GetString(5),
                pairSummary ?? reader.GetString(6),
                pairSummary is not null,
                reader.GetGuid(8),
                reader.IsDBNull(9) ? null : reader.GetGuid(9),
                reader.GetDateTime(10)));
        }

        return new RunContext(
            agentId,
            LlamaCppRequestBuilder.CreateInitialMessages(systemPrompt, durableMessages, durableTools),
            durableMessages
                .Where(message => message.RunId == claim.Id)
                .Select(message => new ProviderTurnMessage(message.Role, message.Content))
                .ToList(),
            codexThreadId);
    }

    private static async Task PersistToolStartedAsync(
        string connectionString,
        RunClaim claim,
        Guid executionId,
        CancellationToken cancellationToken)
    {
        const string sql = """
            UPDATE tool_executions
            SET status = 'running', started_at = clock_timestamp()
            WHERE id = @id AND run_id = @run_id AND owner_user_id = @owner_user_id
              AND conversation_id = @conversation_id AND status = 'pending'
              AND EXISTS (
                  SELECT 1 FROM runs
                  WHERE runs.id = @run_id
                    AND runs.owner_user_id = @owner_user_id
                    AND runs.conversation_id = @conversation_id
                    AND runs.status = 'running');
            """;
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("id", executionId);
        command.Parameters.AddWithValue("run_id", claim.Id);
        command.Parameters.AddWithValue("owner_user_id", claim.OwnerUserId);
        command.Parameters.AddWithValue("conversation_id", claim.ConversationId);
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
        {
            throw new InvalidOperationException("Tool request was no longer pending in an active run.");
        }
    }

    private static async Task PersistAcceptedProviderTurnAsync(
        string connectionString,
        RunClaim claim,
        Guid agentId,
        int? reasoningSequence,
        string? reasoningContent,
        int? assistantSequence,
        string? assistantContent,
        int firstToolSequence,
        int firstToolRunSequence,
        IReadOnlyList<ParsedToolCall> calls,
        CancellationToken cancellationToken,
        Guid? internalProviderTurnId = null)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var providerTurnId = internalProviderTurnId ?? Guid.NewGuid();
        Guid? assistantMessageId = null;

        await using (var lockRun = new NpgsqlCommand("""
            SELECT 1
            FROM runs
            WHERE id = @run_id
              AND owner_user_id = @owner_user_id
              AND conversation_id = @conversation_id
              AND status = 'running'
            FOR UPDATE;
            """, connection, transaction))
        {
            AddActiveRunParameters(lockRun, claim);
            if (await lockRun.ExecuteScalarAsync(cancellationToken) is null)
                throw new InvalidOperationException(
                    "Run was no longer active while saving its accepted provider turn.");
        }

        if (reasoningSequence is int reasoningAt)
        {
            await using var insert = new NpgsqlCommand("""
                INSERT INTO reasoning_messages (
                    id, owner_user_id, conversation_id, run_id, run_sequence, content)
                SELECT @id, owner_user_id, conversation_id, id, @run_sequence, @content
                FROM runs
                WHERE id = @run_id AND owner_user_id = @owner_user_id
                  AND conversation_id = @conversation_id AND status = 'running';
                """, connection, transaction);
            insert.Parameters.AddWithValue("id", Guid.NewGuid());
            insert.Parameters.AddWithValue("run_sequence", reasoningAt);
            insert.Parameters.AddWithValue("content", reasoningContent!);
            AddActiveRunParameters(insert, claim);
            if (await insert.ExecuteNonQueryAsync(cancellationToken) != 1)
                throw new InvalidOperationException("Run was no longer active while saving its accepted provider turn.");
        }

        if (assistantSequence is int assistantAt)
        {
            assistantMessageId = Guid.NewGuid();
            await using var insert = new NpgsqlCommand("""
                INSERT INTO messages (
                    id, owner_user_id, conversation_id, run_id, run_sequence, role, content)
                SELECT @id, owner_user_id, conversation_id, id, @run_sequence, 'assistant', @content
                FROM runs
                WHERE id = @run_id AND owner_user_id = @owner_user_id
                  AND conversation_id = @conversation_id AND status = 'running';
                """, connection, transaction);
            insert.Parameters.AddWithValue("id", assistantMessageId.Value);
            insert.Parameters.AddWithValue("run_sequence", assistantAt);
            insert.Parameters.AddWithValue("content", assistantContent!);
            AddActiveRunParameters(insert, claim);
            if (await insert.ExecuteNonQueryAsync(cancellationToken) != 1)
                throw new InvalidOperationException("Run was no longer active while saving its accepted provider turn.");
        }

        for (var index = 0; index < calls.Count; index++)
        {
            var parsedCall = calls[index];
            await using var insert = new NpgsqlCommand("""
                WITH accepted_at AS (SELECT clock_timestamp() AS value)
                INSERT INTO tool_executions (
                    id, owner_user_id, agent_id, conversation_id, run_id,
                    sequence, run_sequence, provider_call_id, provider_turn_id,
                    provider_tool_name, provider_arguments_json, assistant_message_id,
                    command, status, error, provider_result_content,
                    requested_at, completed_at)
                SELECT @id, @owner_user_id, @agent_id, @conversation_id, @run_id,
                       @sequence, @run_sequence, @provider_call_id, @provider_turn_id,
                       @provider_tool_name, @provider_arguments_json, @assistant_message_id,
                       @command, @status, @error, @provider_result_content,
                       accepted_at.value,
                       CASE WHEN @status = 'malformed_arguments' THEN accepted_at.value ELSE NULL END
                FROM runs, accepted_at
                WHERE id = @run_id AND owner_user_id = @owner_user_id
                  AND conversation_id = @conversation_id AND status = 'running';
                """, connection, transaction);
            AddToolIdentityParameters(
                insert, parsedCall.ExecutionId, claim, agentId,
                firstToolSequence + index, firstToolRunSequence + index,
                parsedCall.Call.ProviderCallId);
            insert.Parameters.AddWithValue("provider_turn_id", providerTurnId);
            insert.Parameters.AddWithValue("provider_tool_name", parsedCall.Call.Name);
            insert.Parameters.AddWithValue("provider_arguments_json", parsedCall.Call.ArgumentsJson);
            insert.Parameters.AddWithValue(
                "assistant_message_id", (object?)assistantMessageId ?? DBNull.Value);
            insert.Parameters.AddWithValue(
                "command", (object?)(parsedCall.ArgumentError is null
                    ? parsedCall.Command ?? parsedCall.Call.Name
                    : null) ?? DBNull.Value);
            insert.Parameters.AddWithValue(
                "status", parsedCall.ArgumentError is null ? "pending" : "malformed_arguments");
            insert.Parameters.AddWithValue(
                "error", (object?)(parsedCall.ArgumentError is null
                    ? null
                    : Bound(parsedCall.ArgumentError, ExecTool.MaxErrorLength)) ?? DBNull.Value);
            insert.Parameters.AddWithValue(
                "provider_result_content", parsedCall.ArgumentError is null
                    ? DBNull.Value
                    : JsonSerializer.Serialize(new
                    {
                        error = Bound(parsedCall.ArgumentError, ExecTool.MaxErrorLength)
                    }));
            if (await insert.ExecuteNonQueryAsync(cancellationToken) != 1)
                throw new InvalidOperationException("Run was no longer active while saving its accepted provider turn.");
        }

        await transaction.CommitAsync(cancellationToken);
    }

    private static void AddActiveRunParameters(NpgsqlCommand command, RunClaim claim)
    {
        command.Parameters.AddWithValue("run_id", claim.Id);
        command.Parameters.AddWithValue("owner_user_id", claim.OwnerUserId);
        command.Parameters.AddWithValue("conversation_id", claim.ConversationId);
    }

    private static async Task PersistToolCompletedAsync(
        string connectionString,
        RunClaim claim,
        Guid executionId,
        ExecTool.ExecResult result,
        string providerResultContent,
        CancellationToken cancellationToken)
    {
        const string sql = """
            UPDATE tool_executions
            SET status = @status,
                stdout = @stdout,
                stderr = @stderr,
                error = @error,
                exit_code = @exit_code,
                provider_result_content = @provider_result_content,
                completed_at = GREATEST(clock_timestamp(), started_at)
            WHERE id = @id
              AND run_id = @run_id
              AND owner_user_id = @owner_user_id
              AND status = 'running'
              AND EXISTS (
                  SELECT 1 FROM runs
                  WHERE runs.id = @run_id AND runs.owner_user_id = @owner_user_id
                    AND runs.status = 'running');
            """;
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("id", executionId);
        command.Parameters.AddWithValue("run_id", claim.Id);
        command.Parameters.AddWithValue("owner_user_id", claim.OwnerUserId);
        command.Parameters.AddWithValue("status", result.Status);
        command.Parameters.AddWithValue("stdout", result.Stdout);
        command.Parameters.AddWithValue("stderr", result.Stderr);
        command.Parameters.AddWithValue("error", (object?)result.Error ?? DBNull.Value);
        command.Parameters.AddWithValue("exit_code", (object?)result.ExitCode ?? DBNull.Value);
        command.Parameters.AddWithValue("provider_result_content", providerResultContent);
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
        {
            throw new InvalidOperationException("Tool execution was no longer active while saving its result.");
        }
    }

    private static async Task<Guid> PersistBackgroundExecQueuedAsync(
        string connectionString, RunClaim claim, Guid agentId, Guid executionId,
        string commandText, int? requestedTimeoutSeconds, ExecJobStore store,
        IRuntimeSettingsAccessor? runtimeSettingsAccessor, CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var timeoutSeconds = requestedTimeoutSeconds
            ?? (runtimeSettingsAccessor is null
                ? RuntimeSettingsDefaults.DefaultBackgroundExecTimeoutSeconds
                : (await runtimeSettingsAccessor.GetAsync(cancellationToken)).BackgroundExecTimeoutSeconds);
        var timeoutPolicy = requestedTimeoutSeconds switch
        {
            -1 => "unlimited",
            not null => "override",
            null => "default"
        };
        var jobId = await store.EnqueueAsync(
            claim, agentId, executionId, commandText, timeoutPolicy, timeoutSeconds,
            connection, transaction, cancellationToken);
        var providerContent = JsonSerializer.Serialize(new
        {
            status = "queued", background = true, job_id = jobId
        });
        await using var complete = new NpgsqlCommand("""
            UPDATE tool_executions
            SET status = 'succeeded', stdout = @stdout, exit_code = 0,
                provider_result_content = @stdout,
                completed_at = GREATEST(clock_timestamp(), started_at)
            WHERE id = @id AND run_id = @run_id AND owner_user_id = @owner
              AND conversation_id = @conversation AND status = 'running';
            """, connection, transaction);
        complete.Parameters.AddWithValue("id", executionId);
        complete.Parameters.AddWithValue("run_id", claim.Id);
        complete.Parameters.AddWithValue("owner", claim.OwnerUserId);
        complete.Parameters.AddWithValue("conversation", claim.ConversationId);
        complete.Parameters.AddWithValue("stdout", providerContent);
        if (await complete.ExecuteNonQueryAsync(cancellationToken) != 1)
            throw new InvalidOperationException("Background exec enqueue lost its active tool execution.");
        await transaction.CommitAsync(cancellationToken);
        return jobId;
    }

    private static Task PersistStructuredToolCompletedAsync(
        string connectionString,
        RunClaim claim,
        Guid executionId,
        string providerResultContent,
        string status,
        string? error,
        CancellationToken cancellationToken) =>
        PersistToolCompletedAsync(
            connectionString,
            claim,
            executionId,
            new ExecTool.ExecResult(
                status,
                "",
                "",
                status == "succeeded" ? 0 : null,
                error is null ? null : Bound(error, ExecTool.MaxErrorLength)),
            providerResultContent,
            cancellationToken);

    private static string ProviderToolResultContent(ExecTool.ExecResult result) =>
        JsonSerializer.Serialize(ExecTool.ToProviderPayload(result));

    private static void AddToolIdentityParameters(
        NpgsqlCommand command,
        Guid id,
        RunClaim claim,
        Guid agentId,
        int sequence,
        int runSequence,
        string providerCallId)
    {
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("owner_user_id", claim.OwnerUserId);
        command.Parameters.AddWithValue("agent_id", agentId);
        command.Parameters.AddWithValue("conversation_id", claim.ConversationId);
        command.Parameters.AddWithValue("run_id", claim.Id);
        command.Parameters.AddWithValue("sequence", sequence);
        command.Parameters.AddWithValue("run_sequence", runSequence);
        command.Parameters.AddWithValue("provider_call_id", providerCallId);
    }

    private static async Task PersistAssistantPartAsync(
        string connectionString,
        RunClaim claim,
        int runSequence,
        string content,
        CancellationToken cancellationToken)
    {
        const string sql = """
            INSERT INTO messages (id, owner_user_id, conversation_id, run_id, run_sequence, role, content)
            SELECT @message_id, owner_user_id, conversation_id, id, @run_sequence, 'assistant', @content
            FROM runs
            WHERE id = @run_id AND owner_user_id = @owner_user_id
              AND conversation_id = @conversation_id AND status = 'running';
            """;
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("message_id", Guid.NewGuid());
        command.Parameters.AddWithValue("run_sequence", runSequence);
        command.Parameters.AddWithValue("content", content);
        command.Parameters.AddWithValue("run_id", claim.Id);
        command.Parameters.AddWithValue("owner_user_id", claim.OwnerUserId);
        command.Parameters.AddWithValue("conversation_id", claim.ConversationId);
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
            throw new InvalidOperationException("Run was no longer active while saving assistant content.");
    }

    private static async Task PersistReasoningAsync(
        string connectionString,
        RunClaim claim,
        int runSequence,
        string content,
        CancellationToken cancellationToken)
    {
        const string sql = """
            INSERT INTO reasoning_messages (
                id, owner_user_id, conversation_id, run_id, run_sequence, content)
            SELECT @id, owner_user_id, conversation_id, id, @run_sequence, @content
            FROM runs
            WHERE id = @run_id AND owner_user_id = @owner_user_id
              AND conversation_id = @conversation_id AND status = 'running';
            """;
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("id", Guid.NewGuid());
        command.Parameters.AddWithValue("run_sequence", runSequence);
        command.Parameters.AddWithValue("content", content);
        command.Parameters.AddWithValue("run_id", claim.Id);
        command.Parameters.AddWithValue("owner_user_id", claim.OwnerUserId);
        command.Parameters.AddWithValue("conversation_id", claim.ConversationId);
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
            throw new InvalidOperationException("Run was no longer active while saving reasoning content.");
    }

    internal static async Task<int> PersistPartialProviderTurnAsync(
        string connectionString,
        RunClaim claim,
        int runSequence,
        OpenAiChatStreamParser.PartialProviderTurn partialTurn,
        CancellationToken cancellationToken)
    {
        const string reasoningSql = """
            INSERT INTO reasoning_messages (
                id, owner_user_id, conversation_id, run_id, run_sequence, content)
            SELECT @id, owner_user_id, conversation_id, id, @run_sequence, @content
            FROM runs
            WHERE id = @run_id AND owner_user_id = @owner_user_id
              AND conversation_id = @conversation_id AND status = 'running';
            """;
        const string assistantSql = """
            INSERT INTO messages (id, owner_user_id, conversation_id, run_id, run_sequence, role, content)
            SELECT @id, owner_user_id, conversation_id, id, @run_sequence, 'assistant', @content
            FROM runs
            WHERE id = @run_id AND owner_user_id = @owner_user_id
              AND conversation_id = @conversation_id AND status = 'running';
            """;

        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var nextSequence = runSequence;

        if (partialTurn.ReasoningContent is { Length: > 0 } reasoning)
        {
            await InsertPartialAsync(reasoningSql, reasoning, nextSequence++);
        }
        if (!string.IsNullOrWhiteSpace(partialTurn.Content))
        {
            var content = partialTurn.Content;
            await InsertPartialAsync(assistantSql, content, nextSequence++);
        }

        await transaction.CommitAsync(cancellationToken);
        return nextSequence;

        async Task InsertPartialAsync(string sql, string content, int sequence)
        {
            await using var command = new NpgsqlCommand(sql, connection, transaction);
            command.Parameters.AddWithValue("id", Guid.NewGuid());
            command.Parameters.AddWithValue("run_sequence", sequence);
            command.Parameters.AddWithValue("content", content);
            command.Parameters.AddWithValue("run_id", claim.Id);
            command.Parameters.AddWithValue("owner_user_id", claim.OwnerUserId);
            command.Parameters.AddWithValue("conversation_id", claim.ConversationId);
            if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
                throw new InvalidOperationException("Run was no longer active while saving partial provider output.");
        }
    }

    private static async Task PersistSuccessAsync(
        string connectionString,
        RunClaim claim,
        int runSequence,
        string content,
        CancellationToken cancellationToken)
    {
        const string insertSql = """
            INSERT INTO messages (id, owner_user_id, conversation_id, run_id, run_sequence, role, content)
            SELECT @message_id, owner_user_id, conversation_id, id, @run_sequence, 'assistant', @content
            FROM runs
            WHERE id = @run_id
              AND owner_user_id = @owner_user_id
              AND conversation_id = @conversation_id
              AND status = 'running'
            RETURNING id, conversation_id, role, content, created_at;
            """;
        const string completeSql = """
            UPDATE runs
            SET status = 'succeeded', completed_at = GREATEST(clock_timestamp(), started_at), error = NULL
            WHERE id = @run_id AND status = 'running';
            """;

        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using (var insert = new NpgsqlCommand(insertSql, connection, transaction))
        {
            insert.Parameters.AddWithValue("message_id", Guid.NewGuid());
            insert.Parameters.AddWithValue("content", content);
            insert.Parameters.AddWithValue("run_sequence", runSequence);
            insert.Parameters.AddWithValue("run_id", claim.Id);
            insert.Parameters.AddWithValue("owner_user_id", claim.OwnerUserId);
            insert.Parameters.AddWithValue("conversation_id", claim.ConversationId);
            await using var reader = await insert.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                throw new InvalidOperationException("Run was no longer active while saving its assistant message.");
            }
            _ = reader.GetGuid(0);
        }

        await using (var complete = new NpgsqlCommand(completeSql, connection, transaction))
        {
            complete.Parameters.AddWithValue("run_id", claim.Id);
            if (await complete.ExecuteNonQueryAsync(cancellationToken) != 1)
            {
                throw new InvalidOperationException("Run was no longer active while completing it.");
            }
        }

        await transaction.CommitAsync(cancellationToken);
    }

    private static async Task PersistUsageAsync(
        string connectionString,
        RunClaim claim,
        long? promptTokens,
        long? completionTokens,
        long? cachedPromptTokens,
        CancellationToken cancellationToken)
    {
        const string sql = """
            UPDATE runs SET prompt_tokens = @prompt_tokens,
                completion_tokens = @completion_tokens,
                total_tokens = CASE WHEN @prompt_tokens IS NULL THEN NULL ELSE @prompt_tokens + @completion_tokens END,
                cached_prompt_tokens = @cached_prompt_tokens
            WHERE id = @id AND owner_user_id = @owner_user_id
              AND conversation_id = @conversation_id AND status = 'running';
            """;
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("id", claim.Id);
        command.Parameters.AddWithValue("owner_user_id", claim.OwnerUserId);
        command.Parameters.AddWithValue("conversation_id", claim.ConversationId);
        command.Parameters.AddWithValue("prompt_tokens", NpgsqlDbType.Bigint, (object?)promptTokens ?? DBNull.Value);
        command.Parameters.AddWithValue("completion_tokens", NpgsqlDbType.Bigint, (object?)completionTokens ?? DBNull.Value);
        command.Parameters.AddWithValue("cached_prompt_tokens", NpgsqlDbType.Bigint, (object?)cachedPromptTokens ?? DBNull.Value);
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
            throw new InvalidOperationException("Run was no longer active while saving token usage.");
    }

    internal static string FailureText(Exception exception, string providerType = ProviderTypes.LlamaCpp)
    {
        var providerLabel = ProviderLabel(providerType);
        return exception switch
        {
            JsonException => $"{providerLabel} returned invalid JSON.",
            HttpRequestException => Bound($"{providerLabel} request failed: {exception.Message}", MaxErrorLength),
            OpenAiChatStreamParser.ProviderCompletionLimitException limit
                when HasPartialOutput(limit.PartialTurn) =>
                $"{CompletionLimitPrefix(limit.Message)}; partial output was saved.",
            OpenAiChatStreamParser.ProviderCompletionLimitException limit =>
                $"{CompletionLimitPrefix(limit.Message)}; no partial output was available.",
            OperationCanceledException when exception is OpenAiChatStreamParser.IProviderStreamFailure failure
                && HasPartialOutput(failure.PartialTurn) => "Provider call timed out; partial output was saved.",
            OpenAiChatStreamParser.ProviderStreamCanceledException or ProviderCallTimeoutException =>
                "Provider call timed out.",
            TimeoutException => "Provider call timed out.",
            OperationCanceledException => "Run was cancelled.",
            InvalidOperationException => Bound(exception.Message, MaxErrorLength),
            _ => "Run failed unexpectedly."
        };
    }

    internal static string ProviderLabel(string providerType) => providerType switch
    {
        ProviderTypes.LlamaCpp => "llama.cpp",
        ProviderTypes.Vllm => "vLLM",
        ProviderTypes.Codex => "Codex",
        _ => "Provider"
    };

    private static bool HasPartialOutput(OpenAiChatStreamParser.PartialProviderTurn partialTurn) =>
        !string.IsNullOrWhiteSpace(partialTurn.Content)
        || partialTurn.ReasoningContent is { Length: > 0 };

    private static string CompletionLimitPrefix(string message) =>
        message.EndsWith(".", StringComparison.Ordinal) ? message[..^1] : message;

    private static bool IsParallelForegroundExec(ParsedToolCall call) =>
        call.ArgumentError is null && call.Command is not null && !call.Background && call.Parallel;

    private static string Bound(string value, int length) =>
        value.Length <= length ? value : value[..length];

    internal static void AddContextContentBytes(ref int aggregateBytes, string content) =>
        LlamaCppRequestBuilder.AddContextContentBytes(ref aggregateBytes, content);

    internal sealed record RunClaim(Guid Id, Guid OwnerUserId, Guid ConversationId,
        Guid ProviderId, string ProviderName, string ProviderType, Uri? ProviderBaseUrl,
        string ProviderModel, string? ProviderReasoningEffort, TimeSpan ProviderRequestTimeout);
    internal sealed class ProviderCallTimeoutException(Exception innerException) : OperationCanceledException(
        "The provider call timed out before its stream completed.", innerException);
    private sealed class FixedHttpClientFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }
    internal static List<ProviderTurnMessage> SelectCodexTurnMessages(
        IReadOnlyList<ProviderTurnMessage> durableTranscript,
        IReadOnlyList<ProviderTurnMessage> currentRunMessages,
        string? providerThreadId)
    {
        var selected = providerThreadId is null ? durableTranscript : currentRunMessages;
        if (selected.Count == 0)
            throw new InvalidOperationException("Codex turn has no new input for its native thread.");
        return selected.ToList();
    }

    internal static List<ProviderTurnMessage> CodexCorrectiveRetryMessages() =>
        [new ProviderTurnMessage("user", TerminalPreambleCorrection)];

    private sealed record RunContext(
        Guid AgentId,
        List<object> Messages,
        List<ProviderTurnMessage> CurrentRunMessages,
        string? CodexThreadId);
    private sealed record ToolCall(string ProviderCallId, string Name, string ArgumentsJson);
    private sealed record ParsedToolCall(
        ToolCall Call,
        string? Command,
        FileTools.ReadFileArguments? ReadFile,
        FileTools.EditFileArguments? EditFile,
        MemoryTools.MemorySearchArguments? Search,
        MemoryTools.MemoryGetArguments? Get,
        MemoryTools.MemoryWriteArguments? Write,
        string? ArgumentError = null,
        Guid ExecutionId = default,
        bool Background = false,
        bool Parallel = false,
        int? TimeoutSeconds = null,
        Guid? ExecStatusJobId = null,
        Guid? ExecCancelJobId = null,
        FileTools.CreateFileArguments? CreateFile = null);
    private sealed record ExecutedToolResult(string Content, bool Success);
    private sealed record ToolExecutionContext(
        string ConnectionString,
        RunClaim Claim,
        Guid AgentId,
        string Workspace,
        ExecJobStore? ExecJobStore,
        IRuntimeSettingsAccessor? RuntimeSettingsAccessor,
        MemoryStore? MemoryStore,
        MemoryWikiStore? MemoryWikiStore,
        MemoryWriteQueue? MemoryWriteQueue,
        AssistantDeltaBroadcaster? DeltaBroadcaster);
}
