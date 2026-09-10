using System.Data;
using System.Text.Json;
using System.Threading.Channels;
using Npgsql;

internal static class ConversationEvents
{
    internal const int HeartbeatIntervalSeconds = 15;
    internal const int MaxSnapshotBytes = 16 * 1024 * 1024;
    private const int MaxMessages = 50;
    private const int MaxRuns = 100;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    internal static async Task StreamAsync(
        Guid conversationId,
        HttpContext context,
        IConfiguration configuration,
        CurrentIdentity currentIdentity,
        IHostApplicationLifetime applicationLifetime,
        AssistantDeltaBroadcaster deltaBroadcaster,
        SseBaselineIdGenerator baselineIds,
        IExecRuntime execRuntime,
        ILoggerFactory loggerFactory)
    {
        var logger = loggerFactory.CreateLogger("ConversationEvents");
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(
            context.RequestAborted,
            applicationLifetime.ApplicationStopping);
        var cancellationToken = cancellation.Token;

        using var subscription = deltaBroadcaster.Subscribe(currentIdentity.User.Id, conversationId);
        if (subscription is null)
        {
            await ApiErrors.WriteAsync(
                context.Response,
                StatusCodes.Status503ServiceUnavailable,
                "Conversation events are temporarily unavailable.");
            return;
        }

        var snapshot = await ReadSnapshotAsync(
            configuration.GetConnectionString("Postgres"),
            conversationId,
            currentIdentity.User.Id,
            execRuntime,
            logger,
            cancellationToken);
        if (snapshot is null)
        {
            await ApiErrors.WriteAsync(context.Response, StatusCodes.Status404NotFound);
            return;
        }

        var serialized = SerializeBounded(snapshot);
        context.Response.StatusCode = StatusCodes.Status200OK;
        context.Response.ContentType = "text/event-stream";
        context.Response.Headers.CacheControl = "no-cache, no-store";
        context.Response.Headers.Append("X-Accel-Buffering", "no");
        await context.Response.StartAsync(cancellationToken);

        try
        {
            await context.Response.WriteAsync("retry: 2000\n", cancellationToken);
            await WriteStateEventAsync(context.Response, serialized, baselineIds.Next(), cancellationToken);

            Task<AssistantDeltaBroadcaster.DeltaEvent>? pendingDelta = null;
            Task<AssistantDeltaBroadcaster.ToolCallStartedEvent>? pendingToolCall = null;
            Task<AssistantDeltaBroadcaster.ProviderProgressEvent>? pendingProviderProgress = null;
            Task<bool>? pendingDurableStateChange = null;
            var heartbeatDelay = Task.Delay(TimeSpan.FromSeconds(HeartbeatIntervalSeconds), cancellationToken);
            var lastResetRunId = Guid.Empty;
            var lastResetBoundary = -1L;
            var lastResetCount = 0;

            void TrackReset(AssistantDeltaBroadcaster.DeltaEvent delta)
            {
                if (!delta.Reset) return;
                if (delta.RunId == lastResetRunId && delta.Boundary == lastResetBoundary)
                {
                    lastResetCount++;
                    return;
                }
                lastResetRunId = delta.RunId;
                lastResetBoundary = delta.Boundary;
                lastResetCount = 1;
            }

            bool HasPrecedingResets(AssistantDeltaBroadcaster.ProviderProgressEvent progress) =>
                progress.RunId == lastResetRunId
                && progress.Boundary == lastResetBoundary
                && lastResetCount >= progress.PrecedingDeltaResetCount;

            while (!cancellationToken.IsCancellationRequested)
            {
                pendingDelta ??= subscription.Reader.ReadAsync(cancellationToken).AsTask();
                pendingToolCall ??= subscription.ToolCalls.ReadAsync(cancellationToken).AsTask();
                pendingProviderProgress ??=
                    subscription.ProviderProgress.ReadAsync(cancellationToken).AsTask();
                pendingDurableStateChange ??=
                    subscription.DurableStateChanges.ReadAsync(cancellationToken).AsTask();
                await Task.WhenAny(
                    pendingToolCall, pendingProviderProgress,
                    pendingDurableStateChange, pendingDelta, heartbeatDelay);

                // A provider tool-call start is intentionally transient: publish it before
                // an authoritative snapshot so the browser can render activity while the
                // provider is still streaming arguments. The durable execution replaces it.
                if (pendingToolCall.IsCompleted)
                {
                    var toolCall = await pendingToolCall;
                    pendingToolCall = null;
                    await WriteToolCallStartedAsync(
                        context.Response, toolCall, cancellationToken);
                    continue;
                }

                // Reset baselines establish the provider-turn boundary. Deliver them before
                // separately buffered progress so a reconnect cannot clear a valid replay,
                // and a new turn cannot inherit the preceding turn's progress.
                if (pendingDelta.IsCompletedSuccessfully
                    && pendingDelta.Result is { Reset: true } reset)
                {
                    pendingDelta = null;
                    await WriteDeltaEventAsync(
                        context.Response, reset, baselineIds, cancellationToken);
                    TrackReset(reset);
                    continue;
                }

                // Durable invalidation has its own coalescing channel so a continuous delta
                // or provider-progress stream cannot starve authoritative state convergence.
                if (pendingDurableStateChange.IsCompleted)
                {
                    await pendingDurableStateChange;
                    pendingDurableStateChange = null;
                    var current = await ReadSnapshotAsync(
                        configuration.GetConnectionString("Postgres"),
                        conversationId,
                        currentIdentity.User.Id,
                        execRuntime,
                        logger,
                        cancellationToken,
                        snapshot.InteractiveSessions);
                    if (current is null) break;

                    var currentSerialized = SerializeBounded(current);
                    if (!currentSerialized.AsSpan().SequenceEqual(serialized))
                    {
                        await WriteStateEventAsync(
                            context.Response, currentSerialized, baselineIds.Next(), cancellationToken);
                        serialized = currentSerialized;
                    }
                    snapshot = current;
                    continue;
                }

                if (pendingProviderProgress.IsCompleted)
                {
                    var progress = await pendingProviderProgress;
                    pendingProviderProgress = null;
                    while (progress.Reset && !HasPrecedingResets(progress))
                    {
                        pendingDelta ??=
                            subscription.Reader.ReadAsync(cancellationToken).AsTask();
                        var precedingReset = await pendingDelta;
                        pendingDelta = null;
                        await WriteDeltaEventAsync(
                            context.Response, precedingReset, baselineIds, cancellationToken);
                        TrackReset(precedingReset);
                    }
                    await WriteProviderProgressAsync(
                        context.Response, progress, cancellationToken);
                    continue;
                }

                if (pendingDelta.IsCompleted)
                {
                    var delta = await pendingDelta;
                    pendingDelta = null;
                    await WriteDeltaEventAsync(context.Response, delta, baselineIds, cancellationToken);
                    TrackReset(delta);
                    continue;
                }

                await heartbeatDelay;
                if (!snapshot.InteractiveSessionsAvailable
                    || snapshot.InteractiveSessions.Any(session => session.CompletedAt is null))
                {
                    var interactiveSessions = await TryListInteractiveSessionsAsync(
                        execRuntime,
                        snapshot.AgentId,
                        snapshot.Runs,
                        logger,
                        cancellationToken);
                    if (interactiveSessions is not null)
                    {
                        var refreshed = snapshot with
                        {
                            InteractiveSessions = interactiveSessions,
                            InteractiveSessionsAvailable = true
                        };
                        var refreshedSerialized = SerializeBounded(refreshed);
                        if (!refreshedSerialized.AsSpan().SequenceEqual(serialized))
                        {
                            await WriteStateEventAsync(
                                context.Response,
                                refreshedSerialized,
                                baselineIds.Next(),
                                cancellationToken);
                            serialized = refreshedSerialized;
                        }
                        snapshot = refreshed;
                    }
                }
                await context.Response.WriteAsync(": heartbeat\n\n", cancellationToken);
                await context.Response.Body.FlushAsync(cancellationToken);
                heartbeatDelay = Task.Delay(
                    TimeSpan.FromSeconds(HeartbeatIntervalSeconds), cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Expected when the browser disconnects or the application stops.
        }
        catch (IOException)
        {
            // The client disconnected while a frame was being written.
        }
        catch (ChannelClosedException)
        {
            // The subscription was closed while the stream was waiting for an event.
        }
    }

    private static byte[] SerializeBounded(ConversationStateSnapshot snapshot)
    {
        var serialized = JsonSerializer.SerializeToUtf8Bytes(snapshot, JsonOptions);
        if (serialized.Length > MaxSnapshotBytes)
        {
            throw new InvalidOperationException(
                $"Conversation event snapshot exceeded the {MaxSnapshotBytes}-byte transport limit.");
        }

        return serialized;
    }

    private static async Task WriteStateEventAsync(
        HttpResponse response,
        byte[] serialized,
        string baselineId,
        CancellationToken cancellationToken)
    {
        await response.WriteAsync($"id: {baselineId}\nevent: conversation-state\ndata: ", cancellationToken);
        await response.Body.WriteAsync(serialized, cancellationToken);
        await response.WriteAsync("\n\n", cancellationToken);
        var flush = await response.BodyWriter.FlushAsync(cancellationToken);
        if (flush.IsCanceled || flush.IsCompleted)
        {
            throw new OperationCanceledException(cancellationToken);
        }
    }

    private static async Task WriteDeltaEventAsync(
        HttpResponse response,
        AssistantDeltaBroadcaster.DeltaEvent delta,
        SseBaselineIdGenerator baselineIds,
        CancellationToken cancellationToken)
    {
        var serialized = JsonSerializer.SerializeToUtf8Bytes(delta, JsonOptions);
        if (delta.Reset)
            await response.WriteAsync($"id: {baselineIds.Next()}\n", cancellationToken);
        await WriteEventAsync(
            response,
            delta.Reset ? "assistant-reset" : "assistant-delta",
            serialized,
            cancellationToken);
    }

    private static async Task WriteToolCallStartedAsync(
        HttpResponse response,
        AssistantDeltaBroadcaster.ToolCallStartedEvent toolCall,
        CancellationToken cancellationToken)
    {
        var serialized = JsonSerializer.SerializeToUtf8Bytes(toolCall, JsonOptions);
        await WriteEventAsync(
            response, "tool-call-started", serialized, cancellationToken);
    }

    private static async Task WriteProviderProgressAsync(
        HttpResponse response,
        AssistantDeltaBroadcaster.ProviderProgressEvent providerProgress,
        CancellationToken cancellationToken)
    {
        byte[] serialized;
        if (providerProgress.Reset)
        {
            if (providerProgress.Progress is not null)
                throw new InvalidOperationException(
                    "A provider-progress reset cannot contain progress.");
            serialized = JsonSerializer.SerializeToUtf8Bytes(new
            {
                providerProgress.ConversationId,
                providerProgress.RunId,
                providerProgress.Sequence,
                reset = true
            }, JsonOptions);
        }
        else
        {
            var progress = ProviderTelemetryContract.ValidateProgress(
                providerProgress.Progress);
            serialized = JsonSerializer.SerializeToUtf8Bytes(new
            {
                providerProgress.ConversationId,
                providerProgress.RunId,
                providerProgress.Sequence,
                reset = false,
                phase = progress.Phase switch
                {
                    HarnessProviderProgressPhase.InputProcessing => "input_processing",
                    _ => throw new InvalidOperationException(
                        "Unsupported provider progress phase.")
                },
                progress.TotalInputTokens,
                progress.CachedInputTokens,
                progress.ProcessedInputTokens,
                progress.ElapsedMilliseconds
            }, JsonOptions);
        }
        await WriteEventAsync(
            response, "provider-progress", serialized, cancellationToken);
    }

    private static async Task WriteEventAsync(
        HttpResponse response,
        string eventName,
        ReadOnlyMemory<byte> serialized,
        CancellationToken cancellationToken)
    {
        await response.WriteAsync($"event: {eventName}\ndata: ", cancellationToken);
        await response.Body.WriteAsync(serialized, cancellationToken);
        await response.WriteAsync("\n\n", cancellationToken);
        var flush = await response.BodyWriter.FlushAsync(cancellationToken);
        if (flush.IsCanceled || flush.IsCompleted)
            throw new OperationCanceledException(cancellationToken);
    }

    private static async Task<ConversationStateSnapshot?> ReadSnapshotAsync(
        string? connectionString,
        Guid conversationId,
        Guid ownerUserId,
        IExecRuntime execRuntime,
        ILogger logger,
        CancellationToken cancellationToken,
        IReadOnlyList<InteractiveSessionSummary>? interactiveFallback = null)
    {
        var sql = $$"""
            SELECT agent_id FROM conversations
            WHERE id = @conversation_id AND owner_user_id = @owner_user_id;

            SELECT id, conversation_id, run_id, run_sequence, role, content, created_at, completion_tokens
            FROM (
                SELECT m.id, m.conversation_id, m.run_id, m.run_sequence, m.role, m.content, m.created_at, m.completion_tokens
                FROM messages m
                WHERE m.conversation_id = @conversation_id
                  AND EXISTS (
                      SELECT 1 FROM conversations c
                      WHERE c.id = m.conversation_id AND c.owner_user_id = @owner_user_id)
                ORDER BY m.created_at DESC, m.id DESC
                LIMIT 50
            ) recent_messages
            ORDER BY created_at, id;

            SELECT attachment.message_id, attachment.id, attachment.original_file_name,
                   attachment.kind, attachment.media_type, attachment.byte_length,
                   encode(attachment.sha256, 'hex'), attachment.workspace_relative_path,
                   attachment.created_at
            FROM message_attachments attachment
            WHERE attachment.owner_user_id=@owner_user_id
              AND attachment.conversation_id=@conversation_id
              AND attachment.message_id IN (
                  SELECT id FROM messages
                  WHERE conversation_id=@conversation_id
                  ORDER BY created_at DESC, id DESC LIMIT 50)
            ORDER BY attachment.message_id, attachment.ordinal;

            SELECT id, conversation_id, run_id, run_sequence, content, created_at
            FROM (
                SELECT id, conversation_id, run_id, run_sequence, content, created_at
                FROM reasoning_messages
                WHERE conversation_id = @conversation_id AND owner_user_id = @owner_user_id
                ORDER BY created_at DESC, id DESC
                LIMIT 50
            ) recent_reasoning
            ORDER BY created_at, id;

            SELECT id, owner_user_id, conversation_id, status,
                   created_at, started_at, completed_at, error, prompt_tokens, completion_tokens, total_tokens, cached_prompt_tokens, cache_write_prompt_tokens, provider_metrics,
                   provider_id, provider_name, provider_model, provider_reasoning_effort, goal_ledger_error
            FROM (
                SELECT id, owner_user_id, conversation_id, status,
                       created_at, started_at, completed_at, error, prompt_tokens, completion_tokens, total_tokens, cached_prompt_tokens, cache_write_prompt_tokens, provider_metrics,
                       provider_id, provider_name, provider_model, provider_reasoning_effort, goal_ledger_error
                FROM runs
                WHERE conversation_id = @conversation_id AND owner_user_id = @owner_user_id
                ORDER BY created_at DESC, id DESC
                LIMIT 100
            ) recent_runs
            ORDER BY created_at, id;

            SELECT te.id, te.owner_user_id, te.agent_id, te.conversation_id, te.run_id,
                   te.sequence, te.run_sequence, te.provider_call_id, te.provider_turn_id,
                   te.provider_tool_name, te.provider_arguments_json,
                   te.command, te.status,
                   te.stdout, te.stderr, te.error, te.exit_code, te.requested_at, te.started_at, te.completed_at
            FROM (
                SELECT id, created_at
                FROM runs
                WHERE conversation_id = @conversation_id AND owner_user_id = @owner_user_id
                ORDER BY created_at DESC, id DESC
                LIMIT 100
            ) recent_runs
            CROSS JOIN LATERAL (
                SELECT id, owner_user_id, agent_id, conversation_id, run_id,
                       sequence, run_sequence, provider_call_id, provider_turn_id,
                       provider_tool_name, provider_arguments_json,
                       command, status, stdout, stderr,
                       error, exit_code, requested_at, started_at, completed_at
                FROM tool_executions
                WHERE run_id = recent_runs.id
                  AND owner_user_id = @owner_user_id
                  AND conversation_id = @conversation_id
                ORDER BY run_sequence, id
            ) te
            ORDER BY recent_runs.created_at, recent_runs.id, te.run_sequence, te.id;

            SELECT id, command, status, created_at, started_at, completed_at, exit_code, error,
                   stdout_bytes, stderr_bytes, stdout_path, stderr_path
            FROM (
                SELECT id, command, status, created_at, started_at, completed_at, exit_code, error,
                       stdout_bytes, stderr_bytes, stdout_path, stderr_path
                FROM exec_jobs
                WHERE conversation_id = @conversation_id AND owner_user_id = @owner_user_id
                ORDER BY created_at DESC, id DESC LIMIT 20
            ) recent_jobs ORDER BY created_at, id;

            SELECT cc.id, cc.conversation_id, cc.parent_compaction_id, cc.trigger_run_id,
                   cc.status, cc.cutoff_kind, cc.cutoff_source_id,
                   cc.source_unit_count, cc.source_rendered_tokens,
                   cc.output_rendered_tokens, cc.context_tokens_before,
                   cc.context_tokens_after, cc.context_maximum_tokens, cc.context_usage_unit,
                   cc.content, cc.recent_content, cc.error, cc.created_at, cc.completed_at,
                   cc.provider_name, cc.provider_model,
                   EXISTS (SELECT 1 FROM execution_scopes s WHERE s.active_compaction_id=cc.id)
            FROM (
                SELECT candidate.*
                FROM conversation_compactions candidate
                INNER JOIN conversations selected
                    ON selected.id = candidate.conversation_id
                   AND selected.owner_user_id = candidate.owner_user_id
                WHERE candidate.conversation_id = @conversation_id
                  AND candidate.owner_user_id = @owner_user_id
                ORDER BY EXISTS (SELECT 1 FROM execution_scopes s WHERE s.active_compaction_id=candidate.id) DESC,
                         candidate.created_at DESC, candidate.id DESC
                LIMIT 50
            ) cc
            INNER JOIN conversations c
                ON c.id = cc.conversation_id AND c.owner_user_id = @owner_user_id
            ORDER BY cc.created_at, cc.id;

            WITH latest AS (
                SELECT * FROM conversation_goal_ledger_updates
                WHERE owner_user_id=@owner_user_id AND conversation_id=@conversation_id
                  AND execution_scope_id={{ExecutionScopes.ContextSelectionSql}}
                  AND EXISTS(SELECT 1 FROM execution_scopes scope WHERE scope.id=execution_scope_id AND scope.kind<>'legacy_unknown')
                ORDER BY revision DESC LIMIT 1
            )
            SELECT latest.id, latest.revision, latest.status, latest.isolated,
                   latest.source_message_id, latest.source_message_created_at,
                   latest.error, latest.started_at, latest.completed_at,
                   latest.provider_name, latest.provider_model,
                   successful.revision, successful.source_message_id,
                   successful.source_message_created_at, successful.ledger::text
            FROM latest
            LEFT JOIN LATERAL (
                SELECT revision, source_message_id, source_message_created_at, ledger
                FROM conversation_goal_ledger_updates candidate
                WHERE candidate.owner_user_id=@owner_user_id
                  AND candidate.conversation_id=@conversation_id
                  AND candidate.status='succeeded'
                  AND candidate.evidence_version=(
                      SELECT evidence_epoch FROM execution_scopes
                      WHERE id=candidate.execution_scope_id AND owner_user_id=@owner_user_id)
                  AND (candidate.observation_cursor IS NOT NULL OR candidate.source_content_sha256=(
                      SELECT sha256(convert_to(content, 'UTF8')) FROM messages
                      WHERE id=candidate.source_message_id AND owner_user_id=@owner_user_id
                        AND conversation_id=@conversation_id))
                  AND candidate.execution_scope_id=latest.execution_scope_id
                ORDER BY candidate.revision DESC LIMIT 1
            ) successful ON TRUE;
            """;

        var messages = new List<MessageState>(MaxMessages);
        var reasoningMessages = new List<ReasoningMessageState>(MaxMessages);
        var runs = new List<RunState>(MaxRuns);
        var tools = new List<ToolExecutionState>();
        var execJobs = new List<ExecJobState>();
        var compactions = new List<ConversationCompactionState>();
        GoalLedgerState? goalLedger = null;
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(
            IsolationLevel.RepeatableRead, cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.Add("scope_run", NpgsqlTypes.NpgsqlDbType.Uuid).Value = DBNull.Value;
        command.Parameters.AddWithValue("conversation_id", conversationId);
        command.Parameters.AddWithValue("owner_user_id", ownerUserId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }
        var agentId = reader.GetGuid(0);

        await reader.NextResultAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            messages.Add(new MessageState(
                reader.GetGuid(0),
                reader.GetGuid(1),
                reader.IsDBNull(2) ? null : reader.GetGuid(2),
                reader.IsDBNull(3) ? null : reader.GetInt32(3),
                reader.GetString(4),
                reader.GetString(5),
                reader.GetDateTime(6), [], reader.IsDBNull(7) ? null : reader.GetInt64(7)));
        }

        await reader.NextResultAsync(cancellationToken);
        var attachments = new Dictionary<Guid, List<AttachmentMetadata>>();
        while (await reader.ReadAsync(cancellationToken))
        {
            var messageId = reader.GetGuid(0);
            if (!attachments.TryGetValue(messageId, out var list))
                attachments[messageId] = list = [];
            list.Add(AttachmentEndpoints.Read(reader, 1));
        }
        messages = messages.Select(message => message with
        {
            Attachments = attachments.GetValueOrDefault(message.Id) ?? []
        }).ToList();

        await reader.NextResultAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            reasoningMessages.Add(new ReasoningMessageState(
                reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(2), reader.GetInt32(3),
                reader.GetString(4), reader.GetDateTime(5)));
        }

        await reader.NextResultAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            runs.Add(new RunState(
                reader.GetGuid(0),
                reader.GetGuid(1),
                reader.GetGuid(2),
                reader.GetString(3),
                reader.GetDateTime(4),
                reader.IsDBNull(5) ? null : reader.GetDateTime(5),
                reader.IsDBNull(6) ? null : reader.GetDateTime(6),
                reader.IsDBNull(7) ? null : reader.GetString(7),
                reader.IsDBNull(8) ? null : reader.GetInt64(8),
                reader.IsDBNull(9) ? null : reader.GetInt64(9),
                reader.IsDBNull(10) ? null : reader.GetInt64(10),
                reader.IsDBNull(11) ? null : reader.GetInt64(11),
                reader.IsDBNull(12) ? null : reader.GetInt64(12),
                ProviderTelemetryContract.DeserializeMetrics(
                    reader.IsDBNull(13) ? null : reader.GetString(13)),
                reader.GetGuid(14),
                reader.GetString(15),
                reader.GetString(16),
                reader.IsDBNull(17) ? null : reader.GetString(17),
                reader.IsDBNull(18) ? null : reader.GetString(18)));
        }

        await reader.NextResultAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var executionId = reader.GetGuid(0);
            var providerToolName = reader.IsDBNull(9) ? null : reader.GetString(9);
            var status = reader.GetString(12);
            tools.Add(new ToolExecutionState(
                executionId,
                reader.GetGuid(1),
                reader.GetGuid(2),
                reader.GetGuid(3),
                reader.GetGuid(4),
                reader.GetInt32(5),
                reader.GetInt32(6),
                reader.GetString(7),
                reader.IsDBNull(8) ? null : reader.GetGuid(8),
                providerToolName,
                reader.IsDBNull(11) ? null : reader.GetString(11),
                status,
                reader.GetString(13),
                reader.GetString(14),
                reader.IsDBNull(15) ? null : reader.GetString(15),
                reader.IsDBNull(16) ? null : reader.GetInt32(16),
                reader.GetDateTime(17),
                reader.IsDBNull(18) ? null : reader.GetDateTime(18),
                reader.IsDBNull(19) ? null : reader.GetDateTime(19),
                AskUserTool.ProjectQuestion(
                    executionId,
                    providerToolName,
                    status,
                    reader.IsDBNull(10) ? null : reader.GetString(10))));
        }

        await reader.NextResultAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            execJobs.Add(new ExecJobState(
                reader.GetGuid(0), reader.GetString(1), reader.GetString(2), reader.GetDateTime(3),
                reader.IsDBNull(4) ? null : reader.GetDateTime(4),
                reader.IsDBNull(5) ? null : reader.GetDateTime(5),
                reader.IsDBNull(6) ? null : reader.GetInt32(6),
                reader.IsDBNull(7) ? null : reader.GetString(7), reader.GetInt64(8), reader.GetInt64(9),
                reader.IsDBNull(10) ? null : reader.GetString(10),
                reader.IsDBNull(11) ? null : reader.GetString(11)));
        }

        await reader.NextResultAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            compactions.Add(new ConversationCompactionState(
                reader.GetGuid(0), reader.GetGuid(1),
                reader.IsDBNull(2) ? null : reader.GetGuid(2),
                reader.IsDBNull(3) ? null : reader.GetGuid(3),
                reader.GetString(4), reader.GetString(5), reader.GetGuid(6),
                reader.GetInt64(7), reader.GetInt64(8),
                reader.IsDBNull(9) ? null : reader.GetInt64(9),
                reader.IsDBNull(10) ? null : reader.GetInt64(10),
                reader.IsDBNull(11) ? null : reader.GetInt64(11),
                reader.IsDBNull(12) ? null : reader.GetInt64(12),
                reader.GetString(13),
                reader.IsDBNull(14) ? null : reader.GetString(14),
                reader.IsDBNull(15) ? null : reader.GetString(15),
                reader.IsDBNull(16) ? null : reader.GetString(16),
                reader.GetDateTime(17),
                reader.IsDBNull(18) ? null : reader.GetDateTime(18),
                reader.GetString(19), reader.GetString(20), reader.GetBoolean(21)));
        }

        await reader.NextResultAsync(cancellationToken);
        if (await reader.ReadAsync(cancellationToken))
        {
            var ledger = reader.IsDBNull(14)
                ? null
                : GoalLedgerContract.ParseStored(reader.GetString(14));
            goalLedger = new(
                reader.GetGuid(0), reader.GetInt64(1), reader.GetString(2),
                reader.GetBoolean(3), reader.GetGuid(4), reader.GetDateTime(5),
                reader.IsDBNull(6) ? null : reader.GetString(6), reader.GetDateTime(7),
                reader.IsDBNull(8) ? null : reader.GetDateTime(8),
                reader.IsDBNull(9) ? null : reader.GetString(9),
                reader.IsDBNull(10) ? null : reader.GetString(10),
                reader.IsDBNull(11) ? null : reader.GetInt64(11),
                reader.IsDBNull(12) ? null : reader.GetGuid(12),
                reader.IsDBNull(13) ? null : reader.GetDateTime(13),
                ledger);
        }

        await reader.DisposeAsync();
        await transaction.CommitAsync(cancellationToken);
        var listedInteractiveSessions = await TryListInteractiveSessionsAsync(
            execRuntime, agentId, runs, logger, cancellationToken);
        var interactiveSessions = listedInteractiveSessions
            ?? interactiveFallback
            ?? [];
        return new ConversationStateSnapshot(
            conversationId, agentId, messages, reasoningMessages, runs, tools,
            execJobs, interactiveSessions, compactions, goalLedger,
            InteractiveSessionsAvailable: listedInteractiveSessions is not null);
    }

    private static async Task<IReadOnlyList<InteractiveSessionSummary>?> TryListInteractiveSessionsAsync(
        IExecRuntime execRuntime,
        Guid agentId,
        IReadOnlyList<RunState> runs,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        var activeRun = runs.LastOrDefault(run => run.Status == "running");
        if (activeRun is null)
            return [];
        try
        {
            return await execRuntime.ListInteractiveSessionsAsync(
                agentId, activeRun.Id, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            logger.LogWarning(
                exception,
                "Could not read interactive session state for run {RunId}",
                activeRun.Id);
            return null;
        }
    }

    private sealed record ConversationStateSnapshot(
        Guid ConversationId,
        Guid AgentId,
        IReadOnlyList<MessageState> Messages,
        IReadOnlyList<ReasoningMessageState> ReasoningMessages,
        IReadOnlyList<RunState> Runs,
        IReadOnlyList<ToolExecutionState> ToolExecutions,
        IReadOnlyList<ExecJobState> ExecJobs,
        IReadOnlyList<InteractiveSessionSummary> InteractiveSessions,
        IReadOnlyList<ConversationCompactionState> Compactions,
        GoalLedgerState? GoalLedger,
        [property: System.Text.Json.Serialization.JsonIgnore]
        bool InteractiveSessionsAvailable);

    private sealed record GoalLedgerState(
        Guid UpdateId,
        long AttemptRevision,
        string Status,
        bool Isolated,
        Guid AttemptSourceMessageId,
        DateTime AttemptSourceCreatedAt,
        string? Error,
        DateTime StartedAt,
        DateTime? CompletedAt,
        string? ProviderName,
        string? ProviderModel,
        long? Revision,
        Guid? ProcessedThroughMessageId,
        DateTime? ProcessedThroughCreatedAt,
        GoalLedger? Ledger);

    private sealed record MessageState(
        Guid Id,
        Guid ConversationId,
        Guid? RunId,
        int? RunSequence,
        string Role,
        string Content,
        DateTime CreatedAt,
        IReadOnlyList<AttachmentMetadata> Attachments,
        long? CompletionTokens = null);

    private sealed record ReasoningMessageState(
        Guid Id,
        Guid ConversationId,
        Guid RunId,
        int RunSequence,
        string Content,
        DateTime CreatedAt);

    private sealed record RunState(
        Guid Id,
        Guid OwnerUserId,
        Guid ConversationId,
        string Status,
        DateTime CreatedAt,
        DateTime? StartedAt,
        DateTime? CompletedAt,
        string? Error,
        long? PromptTokens,
        long? CompletionTokens,
        long? TotalTokens,
        long? CachedPromptTokens,
        long? CacheWritePromptTokens,
        HarnessProviderMetrics? ProviderMetrics,
        Guid ProviderId,
        string ProviderName,
        string ProviderModel,
        string? ProviderReasoningEffort,
        string? GoalLedgerError);

    private sealed record ToolExecutionState(
        Guid Id,
        Guid OwnerUserId,
        Guid AgentId,
        Guid ConversationId,
        Guid RunId,
        int Sequence,
        int RunSequence,
        string ProviderCallId,
        Guid? ProviderTurnId,
        string? ProviderToolName,
        string? Command,
        string Status,
        string Stdout,
        string Stderr,
        string? Error,
        int? ExitCode,
        DateTime RequestedAt,
        DateTime? StartedAt,
        DateTime? CompletedAt,
        UserQuestion? Question);
    private sealed record ExecJobState(
        Guid Id, string Command, string Status, DateTime CreatedAt, DateTime? StartedAt,
        DateTime? CompletedAt, int? ExitCode, string? Error, long StdoutBytes, long StderrBytes,
        string? StdoutPath, string? StderrPath);
    private sealed record ConversationCompactionState(
        Guid Id, Guid ConversationId, Guid? ParentCompactionId, Guid? TriggerRunId,
        string Status, string CutoffKind, Guid CutoffSourceId,
        long SourceUnitCount, long SourceUsage, long? OutputUsage,
        long? ContextUsageBefore, long? ContextUsageAfter, long? ContextUsageMaximum,
        string ContextUsageUnit,
        string? ArchiveContent, string? RecentContent, string? Error,
        DateTime CreatedAt, DateTime? CompletedAt,
        string ProviderName, string ProviderModel, bool Active);
}
