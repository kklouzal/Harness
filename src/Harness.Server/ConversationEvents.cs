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
    private const int MaxTools = 100;
    // UTF-8 input can expand sixfold under JSON escaping. The three content
    // collections each cap raw transfer; serialization enforces the shared ceiling.
    private const int MaxWindowContentBytes = MaxSnapshotBytes / 12;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    internal static async Task StreamAsync(
        Guid conversationId,
        HttpContext context,
        IConfiguration configuration,
        CurrentIdentity currentIdentity,
        IHostApplicationLifetime applicationLifetime,
        AssistantDeltaBroadcaster deltaBroadcaster,
        SseBaselineIdGenerator baselineIds,
        IOwnerRuntimes ownerRuntimes,
        RunExecutionSettlement settlement,
        ExecJobSchedulingPolicy schedulingPolicy,
        ILoggerFactory loggerFactory)
    {
        var logger = loggerFactory.CreateLogger("ConversationEvents");
        // includeOutput=false: older succeeded tool rows carry output sizes, not text (ToolOutputColumns).
        if (!FeatureEndpoints.TryParseIncludeFlag(
                context.Request.Query.TryGetValue("includeOutput", out var includeOutputValue)
                    ? includeOutputValue.ToString() : null,
                out var includeToolOutput))
        {
            await ApiErrors.WriteAsync(context.Response, StatusCodes.Status400BadRequest,
                "includeOutput must be true or false.");
            return;
        }
        var hasLiveWindow = context.Request.Query.TryGetValue("liveWindow", out var liveWindowValues);
        var liveWindowValue = hasLiveWindow ? liveWindowValues.ToString() : "false";
        if (hasLiveWindow && (liveWindowValues.Count != 1 || liveWindowValue is not ("true" or "false")))
        {
            await ApiErrors.WriteAsync(context.Response, StatusCodes.Status400BadRequest,
                "liveWindow must be true or false.");
            return;
        }
        var liveWindow = liveWindowValue == "true";
        var targetedHistory = liveWindow && context.Request.Query.TryGetValue("targetedHistory", out var targetedValue)
            && targetedValue.Count == 1 && targetedValue[0] == "true";
        using var subscription = deltaBroadcaster.Subscribe(currentIdentity.User.Id, conversationId, trackDurableToolChanges: targetedHistory);
        if (subscription is null)
        {
            await ApiErrors.WriteAsync(
                context.Response,
                StatusCodes.Status503ServiceUnavailable,
                "Conversation events are temporarily unavailable.");
            return;
        }

        // Keep the actual first cancellation receipt: a repeated CancelAsync
        // can complete while the first invocation's callbacks still execute.
        using var cancellation = new CancellationTokenSource();
        var cancellationToken = cancellation.Token;
        var cancellationGate = new object();
        Task? firstCancellation = null;
        Task RequestCancellation()
        {
            lock (cancellationGate)
                return firstCancellation ??= cancellation.CancelAsync();
        }
        using var requestCancellation = context.RequestAborted.Register(() => { _ = RequestCancellation(); });
        using var applicationCancellation = applicationLifetime.ApplicationStopping.Register(() => { _ = RequestCancellation(); });
        Task<AssistantDeltaBroadcaster.DeltaEvent>? pendingDelta = null;
        Task<AssistantDeltaBroadcaster.ToolCallStartedEvent>? pendingToolCall = null;
        Task<AssistantDeltaBroadcaster.ProviderProgressEvent>? pendingProviderProgress = null;
        Task<AssistantDeltaBroadcaster.ToolProgressEvent>? pendingToolProgress = null;
        Task<bool>? pendingDurableStateChange = null;
        Task? heartbeatDelay = null;
        Exception? primary = null;
        var expectedPrimary = false;
        var streaming = false;
        try
        {
            // Resolved where the stream first needs the database, after request validation and the subscription.
            var connectionString = ConfigurationValue.Required(configuration.GetConnectionString("Postgres"), "ConnectionStrings:Postgres");
            var queryPlan = PrepareSnapshotQuery(includeToolOutput, liveWindow);
            ConversationStateSnapshot? snapshot;
            try
            {
                snapshot = await ReadSnapshotAsync(
                    connectionString,
                    conversationId,
                    currentIdentity.User.Id,
                    queryPlan,
                    ownerRuntimes,
                    settlement,
                    schedulingPolicy,
                    logger,
                    cancellationToken);
            }
            catch (SnapshotTransportLimitException)
            {
                await ApiErrors.WriteAsync(context.Response, StatusCodes.Status413PayloadTooLarge,
                    "Conversation live state exceeds the transport limit. Reload Harness to use bounded live updates.");
                return;
            }
            if (snapshot is null)
            {
                await ApiErrors.WriteAsync(context.Response, StatusCodes.Status404NotFound);
                return;
            }

            ReadOnlyMemory<byte> serialized;
            try { (snapshot, serialized) = PrepareSnapshot(snapshot with { TargetedHistoryInvalidation = targetedHistory ? true : null }); }
            catch (SnapshotTransportLimitException)
            {
                await ApiErrors.WriteAsync(context.Response, StatusCodes.Status413PayloadTooLarge,
                    "Conversation live state exceeds the transport limit. Reload Harness to use bounded live updates.");
                return;
            }
            context.Response.StatusCode = StatusCodes.Status200OK;
            context.Response.ContentType = "text/event-stream";
            context.Response.Headers.CacheControl = "no-cache, no-store";
            context.Response.Headers.Append("X-Accel-Buffering", "no");
            await context.Response.StartAsync(cancellationToken);
            streaming = true;

            await context.Response.WriteAsync("retry: 2000\n", cancellationToken);
            await WriteStateEventAsync(context.Response, serialized, baselineIds.Next(), cancellationToken);
            await WriteServerTimeAsync(context.Response, snapshot.ServerTime, cancellationToken);

            heartbeatDelay = Task.Delay(TimeSpan.FromSeconds(HeartbeatIntervalSeconds), cancellationToken);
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

            // The hub's boundary increases across turns/runs for this subscription.
            // A completed progress read can outlive a later reset that replaced
            // its queued delta baselines. It must neither wait for those retired
            // baselines nor restore an older sequence after the newer reset.
            // The hub's own boundary also counts: a newer reset can already be published
            // while its delta read task has not completed (continuations run asynchronously).
            bool IsSuperseded(AssistantDeltaBroadcaster.ProviderProgressEvent progress) =>
                progress.Boundary < lastResetBoundary || progress.Boundary < subscription.CurrentBoundary;

            while (!cancellationToken.IsCancellationRequested)
            {
                pendingDelta ??= subscription.Reader.ReadAsync(cancellationToken).AsTask();
                pendingToolCall ??= subscription.ToolCalls.ReadAsync(cancellationToken).AsTask();
                pendingProviderProgress ??=
                    subscription.ProviderProgress.ReadAsync(cancellationToken).AsTask();
                pendingToolProgress ??= subscription.ToolProgress.ReadAsync(cancellationToken).AsTask();
                pendingDurableStateChange ??=
                    subscription.DurableStateChanges.ReadAsync(cancellationToken).AsTask();
                await Task.WhenAny(
                    pendingToolCall, pendingProviderProgress, pendingToolProgress,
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
                    var changedTools = targetedHistory ? subscription.TakeChangedTools() : null;
                    if (changedTools is { Length: 0 }) continue;
                    var current = await ReadSnapshotAsync(
                        connectionString,
                        conversationId,
                        currentIdentity.User.Id,
                        queryPlan,
                        ownerRuntimes,
                        settlement,
                        schedulingPolicy,
                        logger,
                        cancellationToken,
                        snapshot.InteractiveSessions);
                    if (current is null) break;

                    var prepared = PrepareSnapshot(current with { TargetedHistoryInvalidation = snapshot.TargetedHistoryInvalidation });
                    current = prepared.Snapshot;
                    var currentSerialized = prepared.Serialized;
                    if (!currentSerialized.Span.SequenceEqual(serialized.Span))
                    {
                        await WriteStateEventAsync(
                            context.Response, currentSerialized, baselineIds.Next(), cancellationToken);
                        serialized = currentSerialized;
                    }
                    await WriteServerTimeAsync(context.Response, current.ServerTime, cancellationToken);
                    // Publish the window first, then invalidate history: the canonical
                    // reads start after this durable view rather than racing its delivery.
                    // Partial windows cannot attest older simultaneous edits/deletions.
                    if (current.Coverage is { HistoryComplete: false }
                        && (!targetedHistory || NeedsHistoryRepair(changedTools, current.ToolExecutions)))
                        await WriteEventAsync(context.Response, "conversation-history-invalidated",
                            JsonSerializer.SerializeToUtf8Bytes(new { conversationId }, JsonOptions), cancellationToken);
                    snapshot = current;
                    continue;
                }

                if (pendingProviderProgress.IsCompleted)
                {
                    var progress = await pendingProviderProgress;
                    pendingProviderProgress = null;
                    if (IsSuperseded(progress)) continue;
                    while (progress.Reset && !HasPrecedingResets(progress))
                    {
                        pendingDelta ??=
                            subscription.Reader.ReadAsync(cancellationToken).AsTask();
                        var precedingReset = await pendingDelta;
                        pendingDelta = null;
                        await WriteDeltaEventAsync(
                            context.Response, precedingReset, baselineIds, cancellationToken);
                        TrackReset(precedingReset);
                        if (IsSuperseded(progress)) break;
                    }
                    if (IsSuperseded(progress)) continue;
                    await WriteProviderProgressAsync(
                        context.Response, progress, cancellationToken);
                    continue;
                }

                // Latest-only and transient like provider progress; the durable tool state replaces it.
                if (pendingToolProgress.IsCompleted)
                {
                    var toolProgress = await pendingToolProgress;
                    pendingToolProgress = null;
                    await WriteEventAsync(context.Response, "tool-progress",
                        JsonSerializer.SerializeToUtf8Bytes(toolProgress, JsonOptions), cancellationToken);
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
                        ownerRuntimes,
                        settlement,
                        conversationId,
                        connectionString,
                        currentIdentity.User.Id,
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
                        if (!interactiveSessions.SequenceEqual(snapshot.InteractiveSessions))
                        {
                            if (liveWindow)
                                await WriteEventAsync(context.Response, "conversation-interactive-sessions",
                                    SerializeBounded(new { conversationId, snapshot.AgentId, interactiveSessions }), cancellationToken);
                            else
                            {
                                var refreshedSerialized = SerializeBounded(refreshed);
                                await WriteStateEventAsync(context.Response, refreshedSerialized,
                                    baselineIds.Next(), cancellationToken);
                                serialized = refreshedSerialized;
                            }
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
        catch (Exception failure)
        {
            primary = failure;
            // Classify before cleanup cancels this owner. Foreign cancellation
            // and producer errors must not become ordinary disconnects afterward.
            expectedPrimary = streaming && failure is IOException
                || failure is ChannelClosedException { InnerException: null }
                || failure is OperationCanceledException canceled
                    && cancellationToken.IsCancellationRequested && canceled.CancellationToken == cancellationToken;
        }
        finally
        {
            var waits = new Task?[] { pendingDelta, pendingToolCall, pendingProviderProgress, pendingToolProgress,
                pendingDurableStateChange, heartbeatDelay }.OfType<Task>()
                .Select(task => ObserveStreamWaitAsync(task, cancellationToken))
                .Append(RequestCancellation());
            try { await OwnedTaskSettlement.CancelAndJoinAsync(cancellation, waits, primary); }
            catch (Exception outcome) when (expectedPrimary && ReferenceEquals(outcome, primary))
            {
                // Only this exact sole disconnect is quiet. Callback/wait faults
                // retain the primary in the complete settlement outcome.
            }
        }
    }

    private static async Task ObserveStreamWaitAsync(Task task, CancellationToken owner)
    {
        try { await task; }
        catch (OperationCanceledException canceled) when (owner.IsCancellationRequested && canceled.CancellationToken == owner) { }
        catch (ChannelClosedException closed) when (closed.InnerException is null) { }
    }

    internal static bool NeedsHistoryRepair(Guid[]? changedTools, IReadOnlyList<ToolExecutionResponse> visibleTools)
    {
        // A missing tool row may have been shed by a row or byte limit, or
        // displaced when its run ended. Only a transmitted receipt proves coverage.
        if (changedTools is null) return true;
        return changedTools.Any(id => !visibleTools.Any(tool => tool.Id == id));
    }

    // Reflection-based .NET 10 stream serialization flushes between properties
    // and elements. Staging is bounded by the largest schema-bounded property;
    // the destination checks before growth. Whole-row shedding preserves text.
    internal static ReadOnlyMemory<byte> SerializeBounded<T>(T value)
    {
        using var stream = new BoundedSnapshotStream();
        JsonSerializer.Serialize(stream, value, JsonOptions);
        return stream.WrittenMemory;
    }

    private static (ConversationStateSnapshot Snapshot, ReadOnlyMemory<byte> Serialized) PrepareSnapshot(ConversationStateSnapshot snapshot)
    {
        while (true)
        {
            try { return (snapshot, SerializeBounded(snapshot)); }
            catch (SnapshotTransportLimitException) when (snapshot.Coverage is not null)
            {
                // Remove complete rows and declare the resulting window partial.
                // Retain the newest active summary and prioritize active tool receipts.
                if (snapshot.Messages.Count > 0)
                    snapshot = snapshot with
                    {
                        Messages = snapshot.Messages.TakeLast(snapshot.Messages.Count / 2).ToArray(),
                        Coverage = snapshot.Coverage with { MessagesComplete = false }
                    };
                else if (snapshot.Compactions.Count > 1 || snapshot.Compactions.Any(row => !row.Active))
                    snapshot = snapshot with
                    {
                        Compactions = snapshot.Compactions.TakeLast(Math.Max(
                        snapshot.Compactions.Any(row => row.Active) ? 1 : 0, snapshot.Compactions.Count / 2))
                        .Append(snapshot.Compactions.LastOrDefault(row => row.Active)).Where(row => row is not null)
                        .DistinctBy(row => row!.Id).Select(row => row!).OrderBy(row => row.CreatedAt).ThenBy(row => row.Id).ToArray(),
                        Coverage = snapshot.Coverage with { CompactionsComplete = false }
                    };
                else if (snapshot.ToolExecutions.Count > 0)
                    snapshot = snapshot with
                    {
                        ToolExecutions = snapshot.ToolExecutions.Select((tool, index) => (tool, index))
                        .OrderBy(item => snapshot.Runs.Any(run => run.Id == item.tool.RunId && run.Status is "queued" or "running"))
                        .ThenBy(item => item.index).TakeLast(snapshot.ToolExecutions.Count / 2)
                        .OrderBy(item => item.index).Select(item => item.tool).ToArray(),
                        Coverage = snapshot.Coverage with { ToolsComplete = false }
                    };
                else
                    throw;
            }
        }
    }

    internal sealed class SnapshotTransportLimitException() : Exception("Conversation snapshot exceeded its transport budget.");

    private sealed class BoundedSnapshotStream : Stream
    {
        private readonly MemoryStream buffer = new();
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => buffer.Length;
        public override long Position { get => buffer.Position; set => throw new NotSupportedException(); }
        // The returned managed array remains owned by this snapshot after stream
        // disposal; no pool return, mutation or asynchronous producer retains it.
        internal ReadOnlyMemory<byte> WrittenMemory => buffer.ToArray();
        public override void Write(ReadOnlySpan<byte> bytes)
        {
            if (bytes.Length > MaxSnapshotBytes - Length) throw new SnapshotTransportLimitException();
            buffer.Write(bytes);
        }
        public override void Write(byte[] bytes, int offset, int count) => Write(bytes.AsSpan(offset, count));
        public override void Flush() { }
        public override int Read(byte[] bytes, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        protected override void Dispose(bool disposing)
        {
            if (disposing) buffer.Dispose();
            base.Dispose(disposing);
        }
    }

    // The clock the state's timestamps were written by, so a page whose own clock is off still shows a turn's
    // elapsed time and a provider wait's countdown correctly (docs/api.md "server-time").
    private static Task WriteServerTimeAsync(HttpResponse response, DateTime serverTime, CancellationToken cancellationToken) =>
        WriteEventAsync(response, "server-time", JsonSerializer.SerializeToUtf8Bytes(new { now = serverTime }, JsonOptions), cancellationToken);

    private static async Task WriteStateEventAsync(
        HttpResponse response,
        ReadOnlyMemory<byte> serialized,
        string baselineId,
        CancellationToken cancellationToken)
    {
        await response.WriteAsync($"id: {baselineId}\nevent: conversation-state\ndata: ", cancellationToken);
        await response.Body.WriteAsync(serialized, cancellationToken);
        await response.WriteAsync("\n\n", cancellationToken);
        var flush = await response.BodyWriter.FlushAsync(cancellationToken);
        if (flush.IsCanceled || flush.IsCompleted)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new IOException("The conversation event stream closed while flushing.");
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
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new IOException("The conversation event stream closed while flushing.");
        }
    }

    // Query policy is fixed by this connection's capability flags. Build once,
    // while owner IDs, fallback runs, configuration and capacity remain live inputs.
    private sealed record SnapshotQueryPlan(bool IncludeToolOutput, bool LiveWindow, string Sql, string? LegacySizeSql);

    private static SnapshotQueryPlan PrepareSnapshotQuery(bool includeToolOutput, bool liveWindow)
    {
        var messageWindowSql = $$"""
            SELECT measured.* FROM (
                SELECT candidate.*, count(*) OVER () AS window_count,
                       sum(octet_length(content)::bigint) OVER () AS window_bytes,
                       sum(octet_length(content)::bigint) OVER (ORDER BY created_at DESC, id DESC) AS input_bytes
                FROM (SELECT id, conversation_id, run_id, run_sequence, role, content, created_at, completion_tokens,
                        NOT {{TranscriptVisibility.MessageSql("messages")}} AS rewound
                    FROM messages WHERE conversation_id=@conversation_id AND owner_user_id=@owner_user_id
                    ORDER BY created_at DESC, id DESC LIMIT {{(liveWindow ? MaxMessages + 1 : MaxMessages)}}) candidate
            ) measured
            {{(liveWindow ? $"WHERE input_bytes <= {MaxWindowContentBytes}" : "")}}
            """;
        var sql = $$"""
            SELECT agent_id, clock_timestamp() FROM conversations
            WHERE id = @conversation_id AND owner_user_id = @owner_user_id;

            SELECT id, conversation_id, run_id, run_sequence, role, content, created_at, completion_tokens, rewound,
                   window_count, window_bytes FROM ({{messageWindowSql}}) recent_messages
            ORDER BY created_at, id;

            SELECT attachment.message_id, attachment.id, attachment.original_file_name,
                   attachment.kind, attachment.media_type, attachment.byte_length,
                   encode(attachment.sha256, 'hex'), attachment.workspace_relative_path,
                   attachment.created_at, attachment.source_tool_execution_id
            FROM message_attachments attachment
            WHERE attachment.owner_user_id=@owner_user_id
              AND attachment.conversation_id=@conversation_id
              AND attachment.message_id IN (SELECT id FROM ({{messageWindowSql}}) selected_messages)
            ORDER BY attachment.message_id, attachment.ordinal;

            {{MessageSkillChips.MessagesSql($"a.message_id IN (SELECT id FROM ({messageWindowSql}) selected_messages WHERE role='user')")}}

            SELECT id, conversation_id, run_id, run_sequence, {{(liveWindow ? "octet_length(content)" : "content")}}, created_at,
                   NOT {{TranscriptVisibility.ToolSql("recent_reasoning")}}
            FROM (
                SELECT id, conversation_id, run_id, run_sequence, content, created_at
                FROM reasoning_messages
                WHERE conversation_id = @conversation_id AND owner_user_id = @owner_user_id
                ORDER BY created_at DESC, id DESC
                LIMIT {{(liveWindow ? MaxMessages + 1 : MaxMessages)}}
            ) recent_reasoning
            ORDER BY created_at, id;

            SELECT id, owner_user_id, conversation_id, status,
                   created_at, started_at, completed_at, error, prompt_tokens, completion_tokens, total_tokens, cached_prompt_tokens, cache_write_prompt_tokens, provider_metrics,
                   provider_id, provider_name, provider_model, provider_reasoning_effort, goal_ledger_error, stop_reason,
                   {{RunResponse.WakeSql("runs")}},
                   {{RunResponse.ProviderWaitSql}}
            FROM runs
            WHERE conversation_id=@conversation_id AND owner_user_id=@owner_user_id AND (
                id IN (SELECT id FROM runs WHERE conversation_id=@conversation_id AND owner_user_id=@owner_user_id
                    ORDER BY created_at DESC,id DESC LIMIT {{(liveWindow ? MaxRuns + 1 : MaxRuns)}})
                {{(liveWindow ? "OR status IN ('queued','running')" : "")}}
                OR id=ANY(@fallback_runs))
            ORDER BY created_at, id;

            SELECT te.id, te.owner_user_id, te.agent_id, te.conversation_id, te.run_id,
                   te.sequence, te.run_sequence, te.provider_call_id, te.provider_turn_id,
                   te.provider_tool_name, CASE WHEN te.provider_tool_name = 'ask_user' AND te.status = 'succeeded'
                       THEN te.provider_arguments_json ELSE NULL END,
                   te.command, te.status,
                   {{ToolOutputColumns.Output("te", includeToolOutput, transactionTime: true)}}, te.error, te.exit_code, te.requested_at, te.started_at,
                   te.completed_at, NOT {{TranscriptVisibility.ToolSql("te")}}{{ToolOutputColumns.Sizes("te", includeToolOutput)}}
                   {{(liveWindow ? ", te.window_count, te.window_bytes" : "")}}
            FROM (
              SELECT te.*, selected_tools.run_created_at, selected_tools.ordered_run_id,
                     count(*) OVER () AS window_count,
                     row_number() OVER (ORDER BY {{(liveWindow ? "selected_tools.active DESC," : "")}}
                         selected_tools.run_created_at DESC,selected_tools.ordered_run_id DESC,te.run_sequence DESC,te.id DESC) AS window_rank,
                     sum((COALESCE(octet_length(te.command),0)::bigint + COALESCE(octet_length(te.error),0)
                         + CASE WHEN te.provider_tool_name='ask_user' AND te.status='succeeded' THEN COALESCE(octet_length(te.provider_arguments_json),0) ELSE 0 END
                         + {{ToolOutputColumns.Bytes("te", includeToolOutput, transactionTime: true)}})) OVER () AS window_bytes,
                     sum((COALESCE(octet_length(te.command),0)::bigint + COALESCE(octet_length(te.error),0)
                         + CASE WHEN te.provider_tool_name='ask_user' AND te.status='succeeded' THEN COALESCE(octet_length(te.provider_arguments_json),0) ELSE 0 END
                         + {{ToolOutputColumns.Bytes("te", includeToolOutput, transactionTime: true)}})) OVER (
                            ORDER BY {{(liveWindow ? "selected_tools.active DESC," : "")}}
                                     selected_tools.run_created_at DESC, selected_tools.ordered_run_id DESC, te.run_sequence DESC, te.id DESC) AS input_bytes
              FROM (
                SELECT candidate.id, candidate.run_sequence, recent_runs.created_at AS run_created_at,
                       recent_runs.id AS ordered_run_id, recent_runs.status IN ('queued','running') AS active
                FROM (
                    SELECT * FROM (SELECT id, created_at, status FROM runs
                        WHERE conversation_id=@conversation_id AND owner_user_id=@owner_user_id
                        ORDER BY created_at DESC,id DESC LIMIT {{(liveWindow ? MaxRuns + 1 : MaxRuns)}}) recent
                    {{(liveWindow ? "UNION SELECT id,created_at,status FROM runs WHERE conversation_id=@conversation_id AND owner_user_id=@owner_user_id AND status IN ('queued','running')" : "")}}
                ) recent_runs
                CROSS JOIN LATERAL (
                    SELECT id, run_sequence FROM tool_executions
                    WHERE run_id = recent_runs.id AND owner_user_id = @owner_user_id
                      AND conversation_id = @conversation_id
                    ORDER BY run_sequence {{(liveWindow ? "DESC" : "ASC")}}, id {{(liveWindow ? "DESC" : "ASC")}}
                    {{(liveWindow ? $"LIMIT {MaxTools + 1}" : "")}}
                ) candidate
                ORDER BY {{(liveWindow ? "(recent_runs.status IN ('queued','running')) DESC," : "")}}
                         recent_runs.created_at DESC, recent_runs.id DESC, candidate.run_sequence DESC, candidate.id DESC
                {{(liveWindow ? $"LIMIT {MaxTools + 1}" : "")}}
            ) selected_tools
              INNER JOIN tool_executions te ON te.id = selected_tools.id
            ) te
            {{(liveWindow ? $"WHERE te.input_bytes <= {MaxWindowContentBytes} AND te.window_rank <= {MaxTools}" : "")}}
            ORDER BY te.run_created_at, te.ordered_run_id, te.run_sequence, te.id;

            SELECT id, command, status, created_at, started_at, completed_at, exit_code, error,
                   stdout_bytes, stderr_bytes, stdout_path, stderr_path, timeout_seconds, process_settled_at, device_id,
                   (SELECT d.hostname FROM companion_devices d WHERE d.id = recent_jobs.device_id)
            FROM (
                SELECT id, command, status, created_at, started_at, completed_at, exit_code, error,
                       stdout_bytes, stderr_bytes, stdout_path, stderr_path, timeout_seconds, process_settled_at, device_id
                FROM exec_jobs
                WHERE conversation_id = @conversation_id AND owner_user_id = @owner_user_id
                  -- A session of the running run lists with that run's sessions, as a Harness session does.
                  AND NOT (pty_rows IS NOT NULL AND EXISTS (SELECT 1 FROM runs session_run
                      WHERE session_run.id = originating_run_id AND session_run.status = 'running'))
                ORDER BY created_at DESC, id DESC LIMIT 20
            ) recent_jobs ORDER BY created_at, id;

            SELECT cc.id, cc.conversation_id, cc.parent_compaction_id, cc.trigger_run_id,
                   cc.status, cc.cutoff_kind, cc.cutoff_source_id,
                   cc.source_unit_count, cc.source_rendered_tokens,
                   cc.output_rendered_tokens, cc.context_tokens_before,
                   cc.context_tokens_after, cc.context_maximum_tokens, cc.context_usage_unit,
                   cc.content, cc.recent_content, cc.error, cc.created_at, cc.completed_at,
                   cc.provider_name, cc.provider_model,
                   EXISTS (SELECT 1 FROM execution_scopes s WHERE s.active_compaction_id=cc.id),
                   cc.window_count, cc.window_bytes
            FROM (
              SELECT selected.*, count(*) OVER () AS window_count,
                     sum(COALESCE(octet_length(content),0)::bigint+COALESCE(octet_length(recent_content),0)) OVER () AS window_bytes,
                     sum(COALESCE(octet_length(content),0)::bigint+COALESCE(octet_length(recent_content),0)) OVER (
                        ORDER BY EXISTS (SELECT 1 FROM execution_scopes s WHERE s.active_compaction_id=selected.id) DESC,
                                 selected.created_at DESC, selected.id DESC) AS input_bytes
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
                LIMIT {{(liveWindow ? MaxMessages + 1 : MaxMessages)}}
              ) selected
            ) cc
            INNER JOIN conversations c
                ON c.id = cc.conversation_id AND c.owner_user_id = @owner_user_id
            {{(liveWindow ? $"WHERE cc.input_bytes <= {MaxWindowContentBytes}" : "")}}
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
                   successful.source_message_created_at, successful.ledger::text, latest.execution_scope_id,
                   ledger.dirty_generation>ledger.observed_generation,
                   ledger.dirty_generation>ledger.observed_generation
                       AND ledger.failed_generation>=ledger.dirty_generation
            FROM latest
            JOIN goal_ledgers ledger ON ledger.scope_id=latest.execution_scope_id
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

        var legacySizeSql = liveWindow ? null : $"""
                WITH selected_runs AS (SELECT id FROM runs WHERE owner_user_id=@owner_user_id
                    AND conversation_id=@conversation_id ORDER BY created_at DESC,id DESC LIMIT {MaxRuns}),
                bytes AS (
                    SELECT octet_length(content)::bigint+74 AS size FROM (
                        SELECT content FROM messages WHERE owner_user_id=@owner_user_id AND conversation_id=@conversation_id
                        ORDER BY created_at DESC,id DESC LIMIT {MaxMessages}) m
                    UNION ALL SELECT octet_length(content)::bigint+110 FROM (
                        SELECT content FROM reasoning_messages WHERE owner_user_id=@owner_user_id AND conversation_id=@conversation_id
                        ORDER BY created_at DESC,id DESC LIMIT {MaxMessages}) reasoning
                    UNION ALL SELECT 182::bigint+COALESCE(octet_length(command),0)+COALESCE(octet_length(error),0)
                        + {ToolOutputColumns.Bytes("te", includeToolOutput, transactionTime: true)}
                        FROM tool_executions te WHERE run_id IN (SELECT id FROM selected_runs)
                            AND owner_user_id=@owner_user_id AND conversation_id=@conversation_id)
                SELECT COALESCE(sum(size),0) FROM bytes;
                """;
        return new SnapshotQueryPlan(includeToolOutput, liveWindow, sql, legacySizeSql);
    }

    private static async Task<ConversationStateSnapshot?> ReadSnapshotAsync(
        string connectionString,
        Guid conversationId,
        Guid ownerUserId,
        SnapshotQueryPlan queryPlan,
        IOwnerRuntimes ownerRuntimes,
        RunExecutionSettlement settlement,
        ExecJobSchedulingPolicy schedulingPolicy,
        ILogger logger,
        CancellationToken cancellationToken,
        IReadOnlyList<InteractiveSessionSummary>? interactiveFallback = null)
    {
        var liveWindow = queryPlan.LiveWindow;
        var includeToolOutput = queryPlan.IncludeToolOutput;
        var messagesComplete = true;
        var toolsComplete = true;
        var compactionsComplete = true;
        var messages = new List<MessageResponse>(MaxMessages);
        var reasoningMessages = new List<object>(MaxMessages);
        var runs = new List<RunResponse>(MaxRuns);
        var tools = new List<ToolExecutionResponse>();
        var execJobs = new List<ExecJobState>();
        var compactions = new List<ConversationCompactionResponse>();
        GoalLedgerState? goalLedger = null;
        Guid? goalScope = null;
        await using var ownerDb = await OwnerDb.BeginAsync(connectionString, ownerUserId, cancellationToken, IsolationLevel.RepeatableRead);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
        var capacity = await schedulingPolicy.ReadCapacityAsync(connection, transaction, ownerUserId, cancellationToken);
        if (!liveWindow)
        {
            // A lower bound, never an escaped-size upper bound: reject only legacy
            // frames already impossible to admit, before transferring their bodies.
            await using var preflight = new NpgsqlCommand(queryPlan.LegacySizeSql!, connection, transaction);
            preflight.Parameters.AddWithValue("owner_user_id", ownerUserId);
            preflight.Parameters.AddWithValue("conversation_id", conversationId);
            if ((decimal)(await preflight.ExecuteScalarAsync(cancellationToken))! > MaxSnapshotBytes)
                throw new SnapshotTransportLimitException();
        }
        await using var command = new NpgsqlCommand(queryPlan.Sql, connection, transaction);
        command.Parameters.Add("scope_run", NpgsqlTypes.NpgsqlDbType.Uuid).Value = DBNull.Value;
        command.Parameters.AddWithValue("conversation_id", conversationId);
        command.Parameters.AddWithValue("owner_user_id", ownerUserId);
        command.Parameters.AddWithValue("fallback_runs", (interactiveFallback ?? []).Select(session => session.RunId).Distinct().ToArray());
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }
        var agentId = reader.GetGuid(0);
        var serverTime = reader.GetDateTime(1);

        await reader.NextResultAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            messages.Add(MessageResponse.Read(reader));
            if (liveWindow) messagesComplete = reader.GetInt64(9) <= MaxMessages && reader.GetDecimal(10) <= MaxWindowContentBytes;
        }

        await reader.NextResultAsync(cancellationToken);
        var attachments = await AttachmentMetadata.ReadByMessageAsync(reader, cancellationToken);
        await reader.NextResultAsync(cancellationToken);
        var skills = await MessageSkillChips.ReadAsync(reader, cancellationToken);
        messages = messages.Select(message => message with
        {
            Attachments = attachments.GetValueOrDefault(message.Id) ?? [],
            Skills = skills.GetValueOrDefault(message.Id)
        }).ToList();

        await reader.NextResultAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            reasoningMessages.Add(liveWindow ? ReasoningMessageMetadataResponse.Read(reader) : ReasoningMessageResponse.Read(reader));
        }

        await reader.NextResultAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            runs.Add(RunResponse.Read(reader, settlement: settlement));
        }

        await reader.NextResultAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            tools.Add(ToolExecutionResponse.Read(reader));
            if (liveWindow) toolsComplete = reader.GetInt64(includeToolOutput ? 21 : 23) <= MaxTools && reader.GetDecimal(includeToolOutput ? 22 : 24) <= MaxWindowContentBytes;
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
                reader.IsDBNull(11) ? null : reader.GetString(11),
                ExecJobSchedulingPolicy.Describe(reader.GetString(2), !reader.IsDBNull(4),
                    reader.GetInt32(12), capacity, !reader.IsDBNull(13)),
                reader.IsDBNull(14) ? null : reader.GetGuid(14),
                reader.IsDBNull(15) ? null : reader.GetString(15)));
        }

        await reader.NextResultAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            compactions.Add(ConversationCompactionResponse.Read(reader));
            if (liveWindow) compactionsComplete = reader.GetInt64(22) <= MaxMessages && reader.GetDecimal(23) <= MaxWindowContentBytes;
        }

        await reader.NextResultAsync(cancellationToken);
        if (await reader.ReadAsync(cancellationToken))
        {
            goalScope = reader.GetGuid(15);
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
                ledger, reader.GetBoolean(16), reader.GetBoolean(17));
        }

        await reader.DisposeAsync();
        var maintenanceFailures = await ConversationMaintenanceFailures.ReadAsync(
            connection, transaction, ownerUserId, conversationId, null, cancellationToken);
        var coding = await CodingStateSnapshot.ReadAsync(connection, transaction, ownerUserId, conversationId, cancellationToken);
        var subagents = await SubagentStore.ReadListAsync(connection, transaction, ownerUserId, conversationId, cancellationToken);
        var taskLedger = coding is null ? null
            : await TaskLedgerStore.ReadViewAsync(connection, transaction, ownerUserId, conversationId, cancellationToken);
        var elicitations = await McpElicitationService.ListPendingAsync(connection, transaction, ownerUserId, conversationId, cancellationToken);
        var deviceConfirmations = await DeviceConfirmationService.ListPendingAsync(connection, transaction, ownerUserId, conversationId, cancellationToken);
        var pendingSteering = await RunSteeringStore.ReadPendingAsync(connection, transaction, ownerUserId, conversationId, cancellationToken);
        var queuedTurns = await ConversationTurnQueueService.ReadAsync(connection, transaction, ownerUserId, conversationId, null, cancellationToken);
        var queueHold = queuedTurns.Count == 0 ? null
            : await ConversationTurnQueueService.ReadHoldAsync(connection, transaction, ownerUserId, conversationId, cancellationToken);
        if (goalLedger is not null && goalScope is { } deliveryScope)
        {
            var delivery = await GoalGuidanceStore.ReadAsync(connection, transaction, ownerUserId, deliveryScope, cancellationToken);
            goalLedger = goalLedger with { Delivery = delivery is null ? null : GoalGuidanceStore.Status(delivery) };
        }
        await transaction.CommitAsync(cancellationToken);
        var listedInteractiveSessions = await TryListInteractiveSessionsAsync(
            ownerRuntimes, settlement, conversationId, connectionString, ownerUserId, agentId, runs, logger, cancellationToken);
        var interactiveSessions = listedInteractiveSessions
            ?? interactiveFallback
            ?? [];
        var coverage = liveWindow ? new LiveCoverage(
            MessagesComplete: messagesComplete && messages.Count <= MaxMessages,
            ReasoningComplete: reasoningMessages.Count <= MaxMessages,
            RunsComplete: runs.Count <= MaxRuns,
            ToolsComplete: toolsComplete && tools.Count <= MaxTools && runs.Count <= MaxRuns,
            CompactionsComplete: compactionsComplete && compactions.Count <= MaxMessages) : null;
        if (liveWindow)
        {
            messages = messages.TakeLast(MaxMessages).ToList();
            reasoningMessages = reasoningMessages.TakeLast(MaxMessages).ToList();
            // Keep the extra probed run if a tool or interactive session references it.
            var referencedRuns = tools.Select(tool => tool.RunId).Concat(interactiveSessions.Select(session => session.RunId)).ToHashSet();
            runs = runs.Where((run, index) => index >= runs.Count - MaxRuns || run.Status is "queued" or "running" || referencedRuns.Contains(run.Id)).ToList();
            tools = tools.TakeLast(MaxTools).ToList();
            compactions = compactions.Where(row => row.Active)
                .Concat(compactions.Where(row => !row.Active).TakeLast(MaxMessages - compactions.Count(row => row.Active)))
                .OrderBy(row => row.CreatedAt).ThenBy(row => row.Id).ToList();
        }
        return new ConversationStateSnapshot(
            conversationId, agentId, messages, reasoningMessages, runs, tools,
            execJobs, interactiveSessions, compactions, goalLedger,
            MaintenanceFailures: maintenanceFailures,
            Coding: coding,
            Subagents: subagents,
            TaskLedger: taskLedger,
            McpElicitations: elicitations.Count == 0 ? null : elicitations,
            DeviceConfirmations: deviceConfirmations.Count == 0 ? null : deviceConfirmations,
            PendingSteering: pendingSteering,
            QueuedTurns: queuedTurns.Count == 0 ? null : queuedTurns,
            QueueHold: queueHold,
            InteractiveSessionsAvailable: listedInteractiveSessions is not null,
            ServerTime: serverTime,
            Coverage: coverage);
    }

    private static async Task<IReadOnlyList<InteractiveSessionSummary>?> TryListInteractiveSessionsAsync(
        IOwnerRuntimes ownerRuntimes,
        RunExecutionSettlement settlement,
        Guid conversationId,
        string connectionString,
        Guid ownerUserId,
        Guid agentId,
        IReadOnlyList<RunResponse> runs,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        var activeRun = runs.LastOrDefault(run => run.Status == "running");
        if (activeRun is null)
            return [];
        try
        {
            // Passive: a stopped environment has no sessions to report, and this never starts one.
            var scopeId = settlement.ForegroundScopeId(conversationId, activeRun.Id);
            IReadOnlyList<InteractiveSessionSummary> harness = ownerRuntimes.TryRunning(ownerUserId) is { } runtime
                ? await runtime.ListInteractiveSessionsAsync(agentId, scopeId, cancellationToken)
                : [];
            if (scopeId != activeRun.Id)
                harness = harness.Select(session => session with { RunId = activeRun.Id }).ToArray();
            var devices = await DeviceTerminals.ListAsync(connectionString, ownerUserId, agentId, activeRun.Id, cancellationToken);
            return devices.Count == 0 ? harness : [.. harness, .. devices];
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            if (logger.IsEnabled(LogLevel.Warning)) logger.LogWarning(
                exception,
                "Could not read interactive session state for run {RunId}",
                activeRun.Id);
            return null;
        }
    }

    private sealed record ConversationStateSnapshot(
        Guid ConversationId,
        Guid AgentId,
        IReadOnlyList<MessageResponse> Messages,
        IReadOnlyList<object> ReasoningMessages,
        IReadOnlyList<RunResponse> Runs,
        IReadOnlyList<ToolExecutionResponse> ToolExecutions,
        IReadOnlyList<ExecJobState> ExecJobs,
        IReadOnlyList<InteractiveSessionSummary> InteractiveSessions,
        IReadOnlyList<ConversationCompactionResponse> Compactions,
        GoalLedgerState? GoalLedger,
        IReadOnlyList<ConversationMaintenanceFailureResponse> MaintenanceFailures,
        // Coding conversations only: branch, mode, checkpoint summary and open diagnostics (bounded).
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        CodingStateSnapshot.State? Coding,
        // The conversation's listed subagent children (SubagentStore.ReadListAsync); omitted when none is listed.
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        SubagentStore.SubagentList? Subagents,
        // The lead's task ledger (TaskLedgerStore.ReadViewAsync); null without one.
        TaskLedgerStore.View? TaskLedger,
        // Pending MCP requests for the owner's input (McpElicitationService); omitted when none is pending.
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        IReadOnlyList<McpElicitationService.View>? McpElicitations,
        // Pending device calls waiting for the owner's confirmation (DeviceConfirmationService); omitted when none is pending.
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        IReadOnlyList<DeviceConfirmationService.View>? DeviceConfirmations,
        // Steering accepted for the active run and not yet delivered (RunSteeringStore.ReadPendingAsync); omitted when none waits.
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        RunSteeringStore.PendingSteering? PendingSteering,
        // Messages waiting for the active run to end, in the order they will be sent (ConversationTurnQueueService); omitted when none waits.
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        IReadOnlyList<QueuedTurnView>? QueuedTurns,
        // "question" or "stopped" while those messages are held with no run working (ConversationTurnQueueService.ReadHoldAsync); omitted otherwise.
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        string? QueueHold,
        [property: System.Text.Json.Serialization.JsonIgnore]
        bool InteractiveSessionsAvailable,
        // The database clock when this state was read, the clock of every timestamp in it. Sent beside the state as
        // the server-time event, never inside it: an unchanged state must stay byte-equal so it is not sent again.
        [property: System.Text.Json.Serialization.JsonIgnore]
        DateTime ServerTime,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        LiveCoverage? Coverage,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        bool? TargetedHistoryInvalidation = null);

    private sealed record LiveCoverage(bool MessagesComplete, bool ReasoningComplete, bool RunsComplete, bool ToolsComplete, bool CompactionsComplete)
    {
        public bool HistoryComplete => MessagesComplete && ReasoningComplete && RunsComplete && ToolsComplete && CompactionsComplete;
    }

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
        GoalLedger? Ledger,
        bool CatchUpPending,
        bool FailureHeld,
        GoalGuidanceStatus? Delivery = null);

    private sealed record ExecJobState(
        Guid Id, string Command, string Status, DateTime CreatedAt, DateTime? StartedAt,
        DateTime? CompletedAt, int? ExitCode, string? Error, long StdoutBytes, long StderrBytes,
        string? StdoutPath, string? StderrPath, ExecJobSchedulingPolicy.Scheduling Scheduling,
        Guid? NodeId = null, string? NodeLabel = null);

}
