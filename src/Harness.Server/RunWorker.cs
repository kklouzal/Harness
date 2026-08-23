using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Npgsql;
using NpgsqlTypes;

internal sealed class RunWorker(
    IConfiguration configuration,
    LlamaCppSettings settings,
    LlamaCppContextService providerContextService,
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
                    using var client = httpClientFactory.CreateClient("llama.cpp");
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
                        runtimeSettingsAccessor);
                    deltaBroadcaster.NotifyDurableStateChanged(
                        claim.OwnerUserId, claim.ConversationId);
                    deltaBroadcaster.Complete(claim.OwnerUserId, claim.ConversationId, claim.Id);
                }
                catch (OperationCanceledException exception) when (!stoppingToken.IsCancellationRequested)
                {
                    // This is either owner cancellation (already terminal, so the guarded update is a no-op)
                    // or a provider timeout, which must still become failed.
                    await MarkFailedAsync(
                        _connectionString, claim.Id, FailureText(exception), stoppingToken,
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
                        _connectionString, claim.Id, FailureText(exception), stoppingToken,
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
                      r.provider_type, r.provider_base_url, r.provider_model, r.provider_request_timeout_seconds;
            """;

        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new RunClaim(reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(2),
                reader.GetGuid(3), reader.GetString(4), reader.GetString(5), new Uri(reader.GetString(6)),
                reader.GetString(7), TimeSpan.FromSeconds(reader.GetInt32(8)))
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
        IRuntimeSettingsAccessor? runtimeSettingsAccessor = null)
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
        var providerSettings = new LlamaCppSettings(claim.ProviderBaseUrl, claim.ProviderModel, claim.ProviderRequestTimeout);
        var workspace = workspaceSettings.EnsureAgentWorkspace(context.AgentId);
        var endpoint = new Uri(providerSettings.BaseUrl, "v1/chat/completions");
        var messages = context.Messages;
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
            if (providerContextService is null)
                throw new InvalidOperationException(
                    "Provider context admission is required before chat generation.");
            var toolChoice = requireToolOnNextTurn ? "required" : "auto";
            var maxCompletionTokens = (await providerContextService.GetAdmissionAsync(
                providerSettings, messages, toolChoice, cancellationToken)).CompletionTokens;
            using var providerTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            providerTimeout.CancelAfter(providerSettings.RequestTimeout);
            void ResetProviderInactivityDeadline(int _) =>
                providerTimeout.CancelAfter(providerSettings.RequestTimeout);
            OpenAiChatStreamParser.ProviderTurn turn;
            try
            {
                turn = await CallProviderAsync(
                    client,
                    endpoint,
                    providerSettings.Model,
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
                            "llama.cpp cumulative token usage overflowed.", overflow);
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
                    throw new InvalidOperationException("llama.cpp cumulative token usage overflowed.", exception);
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
                    throw new InvalidOperationException("llama.cpp returned an empty terminal assistant response.");
                }

                if (Encoding.UTF8.GetByteCount(turn.Content) > MaxAssistantContentBytes)
                {
                    throw new InvalidOperationException(
                        $"llama.cpp assistant content exceeded the {MaxAssistantContentBytes}-byte UTF-8 limit.");
                }

                if (IsToolFreeActionPreamble(turn.Content, messages))
                {
                    const string reason = "tool-free action preamble";
                    if (terminalPreambleRetries >= MaxTerminalPreambleRetries)
                    {
                        throw new InvalidOperationException(
                            $"llama.cpp repeatedly returned a {reason} after {MaxTerminalPreambleRetries} corrective retry.");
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
                        $"llama.cpp reused duplicate tool-call ID '{Bound(toolCall.Id, 200)}'.");
                }
            }

            var parsedCalls = new List<ParsedToolCall>();
            for (var index = 0; index < turn.ToolCalls.Count; index++)
            {
                var toolCall = turn.ToolCalls[index];
                if (toolCall.Name == ExecTool.Name)
                {
                    if (!ExecTool.TryParseArguments(
                            toolCall.ArgumentsJson,
                            out var command,
                            out var background,
                            out var parallel,
                            out var timeoutSeconds,
                            out var argumentError))
                    {
                        parsedCalls.Add(new ParsedToolCall(
                            toolCall, null, null, null, null, null, null,
                            ArgumentError: argumentError));
                        continue;
                    }
                    parsedCalls.Add(new ParsedToolCall(toolCall, command!, null, null, null, null, null,
                        Background: background, Parallel: parallel, TimeoutSeconds: timeoutSeconds));
                }
                else if (toolCall.Name == ExecStatusTool.Name)
                {
                    if (!ExecStatusTool.TryParseArguments(toolCall.ArgumentsJson, out var jobId, out var argumentError))
                    {
                        parsedCalls.Add(new ParsedToolCall(
                            toolCall, null, null, null, null, null, null,
                            ArgumentError: argumentError));
                        continue;
                    }
                    parsedCalls.Add(new ParsedToolCall(toolCall, null, null, null, null, null, null,
                        ExecStatusJobId: jobId));
                }
                else if (toolCall.Name == ExecCancelTool.Name)
                {
                    if (!ExecCancelTool.TryParseArguments(toolCall.ArgumentsJson, out var jobId, out var argumentError))
                    {
                        parsedCalls.Add(new ParsedToolCall(
                            toolCall, null, null, null, null, null, null,
                            ArgumentError: argumentError));
                        continue;
                    }
                    parsedCalls.Add(new ParsedToolCall(toolCall, null, null, null, null, null, null,
                        ExecCancelJobId: jobId));
                }
                else if (toolCall.Name == FileTools.ReadName)
                {
                    if (!FileTools.TryParseReadArguments(
                            toolCall.ArgumentsJson, out var arguments, out var argumentError))
                    {
                        parsedCalls.Add(new ParsedToolCall(
                            toolCall, null, null, null, null, null, null,
                            ArgumentError: argumentError));
                        continue;
                    }
                    parsedCalls.Add(new ParsedToolCall(
                        toolCall, null, arguments, null, null, null, null));
                }
                else if (toolCall.Name == FileTools.EditName)
                {
                    if (!FileTools.TryParseEditArguments(
                            toolCall.ArgumentsJson, out var arguments, out var argumentError))
                    {
                        parsedCalls.Add(new ParsedToolCall(
                            toolCall, null, null, null, null, null, null,
                            ArgumentError: argumentError));
                        continue;
                    }
                    parsedCalls.Add(new ParsedToolCall(
                        toolCall, null, null, arguments, null, null, null));
                }
                else if (toolCall.Name == FileTools.CreateName)
                {
                    if (!FileTools.TryParseCreateArguments(
                            toolCall.ArgumentsJson, out var arguments, out var argumentError))
                    {
                        parsedCalls.Add(new ParsedToolCall(
                            toolCall, null, null, null, null, null, null,
                            ArgumentError: argumentError));
                        continue;
                    }
                    parsedCalls.Add(new ParsedToolCall(
                        toolCall, null, null, null, null, null, null,
                        CreateFile: arguments));
                }
                else if (toolCall.Name == MemoryTools.SearchName)
                {
                    if (!MemoryTools.TryParseSearchArguments(
                            toolCall.ArgumentsJson, out var arguments, out var argumentError))
                    {
                        parsedCalls.Add(new ParsedToolCall(
                            toolCall, null, null, null, null, null, null,
                            ArgumentError: argumentError));
                        continue;
                    }
                    parsedCalls.Add(new ParsedToolCall(
                        toolCall, null, null, null, arguments, null, null));
                }
                else if (toolCall.Name == MemoryTools.GetName)
                {
                    if (!MemoryTools.TryParseGetArguments(
                            toolCall.ArgumentsJson, out var arguments, out var argumentError))
                    {
                        parsedCalls.Add(new ParsedToolCall(
                            toolCall, null, null, null, null, null, null,
                            ArgumentError: argumentError));
                        continue;
                    }
                    parsedCalls.Add(new ParsedToolCall(
                        toolCall, null, null, null, null, arguments, null));
                }
                else if (toolCall.Name == MemoryTools.WriteName)
                {
                    if (!MemoryTools.TryParseWriteArguments(
                            toolCall.ArgumentsJson, out var arguments, out var argumentError))
                    {
                        parsedCalls.Add(new ParsedToolCall(
                            toolCall, null, null, null, null, null, null,
                            ArgumentError: argumentError));
                        continue;
                    }
                    parsedCalls.Add(new ParsedToolCall(
                        toolCall, null, null, null, null, null, arguments));
                }
                else
                {
                    parsedCalls.Add(new ParsedToolCall(
                        toolCall, null, null, null, null, null, null,
                        ArgumentError: $"llama.cpp requested unknown tool '{Bound(toolCall.Name, 100)}'."));
                }
            }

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

            async Task<ExecTool.ExecResult> ExecuteForegroundExecAsync(ParsedToolCall call)
            {
                var foregroundExecTimeoutSeconds = call.TimeoutSeconds
                    ?? (runtimeSettingsAccessor is null
                        ? RuntimeSettingsDefaults.DefaultForegroundExecTimeoutSeconds
                        : (await runtimeSettingsAccessor.GetAsync(cancellationToken))
                            .ForegroundExecTimeoutSeconds);
                return await ExecTool.ExecuteAsync(
                    call.Command!,
                    workspace,
                    TimeSpan.FromSeconds(foregroundExecTimeoutSeconds),
                    cancellationToken: cancellationToken,
                    executionId: call.ExecutionId);
            }

            async Task<string> ExecuteAndPersistForegroundExecAsync(ParsedToolCall call)
            {
                var resultPersisted = false;
                string content;
                try
                {
                    var result = await ExecuteForegroundExecAsync(call);
                    content = ProviderToolResultContent(result);
                    await PersistToolCompletedAsync(
                        connectionString, claim, call.ExecutionId, result, content, cancellationToken);
                    resultPersisted = true;
                    deltaBroadcaster?.NotifyDurableStateChanged(
                        claim.OwnerUserId, claim.ConversationId);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception exception) when (!resultPersisted)
                {
                    var failure = new ExecTool.ExecResult(
                        "execution_failed", "", "", null,
                        Bound(exception.Message, ExecTool.MaxErrorLength));
                    content = ProviderToolResultContent(failure);
                    await PersistStructuredToolCompletedAsync(
                        connectionString, claim, call.ExecutionId, content,
                        failure.Status, failure.Error, cancellationToken);
                    deltaBroadcaster?.NotifyDurableStateChanged(
                        claim.OwnerUserId, claim.ConversationId);
                }

                if (Encoding.UTF8.GetByteCount(content) > MaxProviderResponseBytes)
                    throw new InvalidOperationException("Tool result exceeded the 1 MiB payload limit.");
                return content;
            }

            for (var callIndex = 0; callIndex < acceptedCalls.Length; callIndex++)
            {
                var parsedCall = acceptedCalls[callIndex];
                if (parsedCall.ArgumentError is not null)
                {
                    messages.Add(new Dictionary<string, object?>
                    {
                        ["role"] = "tool",
                        ["tool_call_id"] = parsedCall.Call.Id,
                        ["content"] = JsonSerializer.Serialize(new
                        {
                            error = Bound(parsedCall.ArgumentError, ExecTool.MaxErrorLength)
                        })
                    });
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
                    foreach (var waveCall in wave)
                    {
                        await PersistToolStartedAsync(
                            connectionString, claim, waveCall.ExecutionId, cancellationToken);
                        deltaBroadcaster?.NotifyDurableStateChanged(
                            claim.OwnerUserId, claim.ConversationId);
                    }

                    // Each invocation owns its completion persistence and notification. Awaiting
                    // the whole wave only gates the ordered provider transcript, not durability.
                    var contents = await Task.WhenAll(
                        wave.Select(ExecuteAndPersistForegroundExecAsync));
                    for (var waveIndex = 0; waveIndex < wave.Length; waveIndex++)
                    {
                        messages.Add(new Dictionary<string, object?>
                        {
                            ["role"] = "tool",
                            ["tool_call_id"] = wave[waveIndex].Call.Id,
                            ["content"] = contents[waveIndex]
                        });
                    }

                    callIndex = waveEnd - 1;
                    continue;
                }

                await PersistToolStartedAsync(
                    connectionString, claim, parsedCall.ExecutionId, cancellationToken);
                deltaBroadcaster?.NotifyDurableStateChanged(
                    claim.OwnerUserId, claim.ConversationId);
                string toolContent;
                var resultPersisted = false;
                try
                {
                    if (parsedCall.Command is not null && parsedCall.Background)
                    {
                        if (execJobStore is null)
                            throw new InvalidOperationException("Background exec storage is unavailable.");
                        var jobId = await PersistBackgroundExecQueuedAsync(
                            connectionString, claim, context.AgentId, parsedCall.ExecutionId,
                            parsedCall.Command, parsedCall.TimeoutSeconds, execJobStore,
                            runtimeSettingsAccessor, cancellationToken);
                        toolContent = JsonSerializer.Serialize(new
                        {
                            status = "queued", background = true, job_id = jobId
                        });
                        resultPersisted = true;
                        execJobStore.NotifyQueued(claim.OwnerUserId, claim.ConversationId);
                        deltaBroadcaster?.NotifyDurableStateChanged(claim.OwnerUserId, claim.ConversationId);
                    }
                    else if (parsedCall.Command is not null)
                    {
                        toolContent = await ExecuteAndPersistForegroundExecAsync(parsedCall);
                        resultPersisted = true;
                    }
                    else if (parsedCall.ExecStatusJobId is Guid jobId)
                    {
                        if (execJobStore is null)
                            throw new InvalidOperationException("Background exec storage is unavailable.");
                        var payload = await execJobStore.GetProviderPayloadAsync(
                            claim.OwnerUserId, claim.ConversationId, jobId, cancellationToken);
                        toolContent = JsonSerializer.Serialize(payload);
                        await PersistStructuredToolCompletedAsync(
                            connectionString, claim, parsedCall.ExecutionId, toolContent,
                            "succeeded", null, cancellationToken);
                        resultPersisted = true;
                    }
                    else if (parsedCall.ExecCancelJobId is Guid cancelJobId)
                    {
                        if (execJobStore is null)
                            throw new InvalidOperationException("Background exec storage is unavailable.");
                        var cancellation = await execJobStore.CancelAsync(
                            claim.OwnerUserId, claim.ConversationId, cancelJobId, cancellationToken);
                        var payload = cancellation.Cancelled
                            ? new { job_id = cancelJobId, status = cancellation.Status, error = (string?)null }
                            : cancellation.Found
                                ? new { job_id = cancelJobId, status = cancellation.Status,
                                    error = (string?)"Background exec job is already terminal." }
                                : new { job_id = cancelJobId, status = cancellation.Status,
                                    error = (string?)"Background exec job was not found in this conversation." };
                        toolContent = JsonSerializer.Serialize(payload);
                        await PersistStructuredToolCompletedAsync(
                            connectionString, claim, parsedCall.ExecutionId, toolContent,
                            "succeeded", null, cancellationToken);
                        resultPersisted = true;
                    }
                    else if (parsedCall.ReadFile is not null)
                    {
                        var result = await FileTools.ReadAsync(
                            parsedCall.ReadFile, workspace, cancellationToken);
                        toolContent = FileTools.ProviderContent(result);
                        await PersistStructuredToolCompletedAsync(
                            connectionString, claim, parsedCall.ExecutionId,
                            toolContent,
                            result.Outcome is "success" ? "succeeded" : "execution_failed",
                            result.Outcome is "success" ? null : result.Error ?? result.Code,
                            cancellationToken);
                        resultPersisted = true;
                        deltaBroadcaster?.NotifyDurableStateChanged(
                            claim.OwnerUserId, claim.ConversationId);
                    }
                    else if (parsedCall.EditFile is not null)
                    {
                        var result = await FileTools.EditAsync(
                            parsedCall.EditFile, workspace, cancellationToken);
                        toolContent = FileTools.ProviderContent(result);
                        await PersistStructuredToolCompletedAsync(
                            connectionString, claim, parsedCall.ExecutionId,
                            toolContent,
                            result.Outcome is "success" or "noop" ? "succeeded" : "execution_failed",
                            result.Outcome is "success" or "noop" ? null : result.Error ?? result.Code,
                            cancellationToken);
                        resultPersisted = true;
                        deltaBroadcaster?.NotifyDurableStateChanged(
                            claim.OwnerUserId, claim.ConversationId);
                    }
                    else if (parsedCall.CreateFile is not null)
                    {
                        var result = await FileTools.CreateAsync(
                            parsedCall.CreateFile, workspace, cancellationToken);
                        toolContent = FileTools.ProviderContent(result);
                        await PersistStructuredToolCompletedAsync(
                            connectionString, claim, parsedCall.ExecutionId,
                            toolContent,
                            result.Outcome is "success" ? "succeeded" : "execution_failed",
                            result.Outcome is "success" ? null : result.Error ?? result.Code,
                            cancellationToken);
                        resultPersisted = true;
                        deltaBroadcaster?.NotifyDurableStateChanged(
                            claim.OwnerUserId, claim.ConversationId);
                    }
                    else
                    {
                        if (parsedCall.Search is not null)
                        {
                            if (memoryStore is null || memoryWikiStore is null)
                                throw new InvalidOperationException("Memory tools are unavailable for this run.");
                            var wikiResults = await memoryWikiStore.SearchAsync(
                                claim.OwnerUserId, context.AgentId,
                                parsedCall.Search.Query, parsedCall.Search.Limit,
                                cancellationToken);
                            var remaining = Math.Max(0, parsedCall.Search.Limit - wikiResults.Count);
                            var messageResults = remaining == 0
                                ? []
                                : await memoryStore.SearchAsync(
                                claim.OwnerUserId,
                                context.AgentId,
                                parsedCall.Search.Query,
                                remaining,
                                cancellationToken);
                            toolContent = JsonSerializer.Serialize(new
                            {
                                results = wikiResults.Select(result => (object)new
                                {
                                    id = MemoryTools.StableId("wiki", result.Id),
                                    source = "wiki",
                                    path = result.Path,
                                    title = result.Title,
                                    updatedAt = result.UpdatedAt,
                                    snippet = result.Snippet
                                })
                                    .Concat(messageResults.Select(result => (object)new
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
                        }
                        else if (parsedCall.Get is not null)
                        {
                            if (memoryStore is null)
                                throw new InvalidOperationException("Memory tools are unavailable for this run.");
                            var page = parsedCall.Get.Source == "wiki" && memoryWikiStore is not null
                                ? await memoryWikiStore.GetByIdAsync(
                                    claim.OwnerUserId, context.AgentId, parsedCall.Get.Id, cancellationToken)
                                : null;
                            var result = parsedCall.Get.Source == "message" && memoryStore is not null
                                ? await memoryStore.GetAsync(
                                claim.OwnerUserId,
                                context.AgentId,
                                parsedCall.Get.Id,
                                cancellationToken)
                                : null;
                            toolContent = JsonSerializer.Serialize(page is not null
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
                        }
                        else if (parsedCall.Write is not null)
                        {
                            if (memoryWriteQueue is null)
                                throw new InvalidOperationException("Memory writes are unavailable for this run.");
                            var queued = await memoryWriteQueue.EnqueueAsync(
                                claim.OwnerUserId, context.AgentId, parsedCall.Write.Content, cancellationToken);
                            toolContent = JsonSerializer.Serialize(new
                            {
                                queued = true,
                                candidateId = queued.Id,
                                queuedAt = queued.CreatedAt
                            });
                        }
                        else throw new InvalidOperationException("Memory tool was not parsed.");

                            if (Encoding.UTF8.GetByteCount(toolContent) > MaxProviderResponseBytes)
                                throw new InvalidOperationException("Tool result exceeded the 1 MiB payload limit.");
                            await PersistStructuredToolCompletedAsync(
                                connectionString,
                                claim,
                                parsedCall.ExecutionId,
                                toolContent,
                                "succeeded",
                                null,
                                cancellationToken);
                            resultPersisted = true;
                            deltaBroadcaster?.NotifyDurableStateChanged(
                                claim.OwnerUserId, claim.ConversationId);
                        }
                    }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception exception) when (!resultPersisted)
                {
                    var failure = new ExecTool.ExecResult(
                        "execution_failed", "", "", null,
                        Bound(exception.Message, ExecTool.MaxErrorLength));
                    toolContent = ProviderToolResultContent(failure);
                    await PersistStructuredToolCompletedAsync(
                        connectionString,
                        claim,
                        parsedCall.ExecutionId,
                        toolContent,
                        failure.Status,
                        failure.Error,
                        cancellationToken);
                    resultPersisted = true;
                    deltaBroadcaster?.NotifyDurableStateChanged(
                        claim.OwnerUserId, claim.ConversationId);
                }

                if (Encoding.UTF8.GetByteCount(toolContent) > MaxProviderResponseBytes)
                    throw new InvalidOperationException("Tool result exceeded the 1 MiB payload limit.");

                messages.Add(new Dictionary<string, object?>
                {
                    ["role"] = "tool",
                    ["tool_call_id"] = parsedCall.Call.Id,
                    ["content"] = toolContent
                });
            }

            // The provider-turn transcript and every requested tool execution are durable
            // before the old ephemeral segment is cleared for the follow-up provider call.
            deltaBroadcaster?.ResetProviderTurn(
                claim.OwnerUserId, claim.ConversationId, claim.Id);
        }
    }

    private static async Task<OpenAiChatStreamParser.ProviderTurn> CallProviderAsync(
        HttpClient client,
        Uri endpoint,
        string model,
        IReadOnlyList<object> messages,
        int maxCompletionTokens,
        string toolChoice,
        Func<string, ValueTask> onContentDelta,
        Func<string, ValueTask> onReasoningDelta,
        CancellationToken cancellationToken,
        Action<int> onResponseBytes)
    {
        var maxStreamBytes = CalculateProviderStreamByteLimit(maxCompletionTokens);
        var requestBytes = LlamaCppRequestBuilder.SerializeChatRequest(
            model,
            messages,
            stream: true,
            maxCompletionTokens,
            toolChoice);

        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = new ByteArrayContent(requestBytes)
        };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        onResponseBytes(0);

        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException(
                $"llama.cpp returned HTTP {(int)response.StatusCode} ({response.StatusCode}).");
        }

        var mediaType = response.Content.Headers.ContentType?.MediaType;
        if (!string.Equals(mediaType, "text/event-stream", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("llama.cpp returned a non-SSE streaming response.");
        }
        if (response.Content.Headers.ContentLength > maxStreamBytes)
        {
            throw new InvalidOperationException(
                $"llama.cpp response exceeded the {maxStreamBytes}-byte stream limit.");
        }

        await using var responseStream = await response.Content.ReadAsStreamAsync(cancellationToken);
        return await OpenAiChatStreamParser.ParseAsync(
            responseStream,
            (delta, _) => onContentDelta(delta),
            (delta, _) => onReasoningDelta(delta),
            cancellationToken,
            onResponseBytes,
            maxStreamBytes);
    }

    internal static int CalculateProviderStreamByteLimit(int maxCompletionTokens)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxCompletionTokens);
        var calculated = OpenAiChatStreamParser.DefaultMaxStreamBytes
            + (long)maxCompletionTokens * ProviderStreamBytesPerCompletionToken;
        return (int)Math.Min(calculated, MaxProviderStreamBytes);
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
            SELECT a.id, a.system_prompt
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
            LlamaCppRequestBuilder.CreateInitialMessages(systemPrompt, durableMessages, durableTools));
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
        CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var providerTurnId = Guid.NewGuid();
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
                firstToolSequence + index, firstToolRunSequence + index, parsedCall.Call.Id);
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

    internal static string FailureText(Exception exception) => exception switch
    {
        JsonException => "llama.cpp returned invalid JSON.",
        HttpRequestException => Bound($"llama.cpp request failed: {exception.Message}", MaxErrorLength),
        OpenAiChatStreamParser.ProviderCompletionLimitException limit
            when HasPartialOutput(limit.PartialTurn) =>
            "llama.cpp exhausted its completion-token budget (finish_reason 'length'); partial output was saved.",
        OpenAiChatStreamParser.ProviderCompletionLimitException =>
            "llama.cpp exhausted its completion-token budget (finish_reason 'length'); no partial output was available.",
        OperationCanceledException when exception is OpenAiChatStreamParser.IProviderStreamFailure failure
            && HasPartialOutput(failure.PartialTurn) => "Provider call timed out; partial output was saved.",
        OpenAiChatStreamParser.ProviderStreamCanceledException or ProviderCallTimeoutException =>
            "Provider call timed out.",
        OperationCanceledException => "Run was cancelled.",
        InvalidOperationException => Bound(exception.Message, MaxErrorLength),
        _ => "Run failed unexpectedly."
    };

    private static bool HasPartialOutput(OpenAiChatStreamParser.PartialProviderTurn partialTurn) =>
        !string.IsNullOrWhiteSpace(partialTurn.Content)
        || partialTurn.ReasoningContent is { Length: > 0 };

    private static bool IsParallelForegroundExec(ParsedToolCall call) =>
        call.ArgumentError is null && call.Command is not null && !call.Background && call.Parallel;

    private static string Bound(string value, int length) =>
        value.Length <= length ? value : value[..length];

    internal static void AddContextContentBytes(ref int aggregateBytes, string content) =>
        LlamaCppRequestBuilder.AddContextContentBytes(ref aggregateBytes, content);

    internal sealed record RunClaim(Guid Id, Guid OwnerUserId, Guid ConversationId,
        Guid ProviderId, string ProviderName, string ProviderType, Uri ProviderBaseUrl,
        string ProviderModel, TimeSpan ProviderRequestTimeout);
    internal sealed class ProviderCallTimeoutException(Exception innerException) : OperationCanceledException(
        "The provider call timed out before its stream completed.", innerException);
    private sealed record RunContext(Guid AgentId, List<object> Messages);
    private sealed record ParsedToolCall(
        OpenAiChatStreamParser.ProviderToolCall Call,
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
}
