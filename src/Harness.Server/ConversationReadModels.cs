using System.Data.Common;
using System.Text.Json;
using System.Text.Json.Serialization;

// REST and the SSE snapshot expose the same fields. Keep the concrete row
// decoders here so additions cannot silently diverge between the two routes.
// Query ownership, scope, transactions and ordering stay with each caller.
// `rewound` (written only when true) marks a row a files-and-conversation rewind
// hid (TranscriptVisibility); its column is the one after the row's own fields.
internal sealed record MessageResponse(
    Guid Id, Guid ConversationId, Guid? RunId, int? RunSequence, string Role,
    string Content, DateTime CreatedAt, IReadOnlyList<AttachmentMetadata> Attachments, long? CompletionTokens = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Rewound = false,
    // The skills the person attached to this user message (MessageSkillChips); absent when none.
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<MessageSkillChip>? Skills = null,
    // Set on what reached the agent during the run RunId, after the work up to RunSequence (DeliveredMessages); absent on
    // every other message.
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DeliveredMessage? Delivered = null)
{
    /// <summary>Columns 0-7 as selected by the message readers; column 8 is the rewound flag, 9 and 10 the origin and offset
    /// of a delivered message.</summary>
    internal static MessageResponse Read(DbDataReader reader) => new(
        reader.GetGuid(0),
        reader.GetGuid(1),
        reader.IsDBNull(2) ? null : reader.GetGuid(2),
        reader.IsDBNull(3) ? null : reader.GetInt32(3),
        reader.GetString(4),
        reader.IsDBNull(9) ? reader.GetString(5) : DeliveredMessages.Text(reader.GetString(9), reader.GetString(5)),
        reader.GetDateTime(6), [], reader.IsDBNull(7) ? null : reader.GetInt64(7), reader.GetBoolean(8),
        Delivered: reader.IsDBNull(9) ? null : new(reader.GetString(9), reader.GetInt32(10)));
}

internal sealed record ReasoningMessageResponse(Guid Id, Guid ConversationId, Guid RunId, int RunSequence, string Content, DateTime CreatedAt,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Rewound = false)
{
    internal static ReasoningMessageResponse Read(DbDataReader reader) => new(
        reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(2), reader.GetInt32(3),
        reader.GetString(4), reader.GetDateTime(5), reader.GetBoolean(6));
}

// The reasoning list without its content (REST `includeContent=false`): the same ordered rows,
// with the content's UTF-8 octet count in place of the text. Content is read on demand by ID.
internal sealed record ReasoningMessageMetadataResponse(
    Guid Id, Guid ConversationId, Guid RunId, int RunSequence, int ContentBytes, DateTime CreatedAt,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Rewound = false)
{
    internal static ReasoningMessageMetadataResponse Read(DbDataReader reader) => new(
        reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(2), reader.GetInt32(3),
        reader.GetInt32(4), reader.GetDateTime(5), reader.GetBoolean(6));
}

internal sealed record ReasoningContentResponse(Guid Id, string Content);

internal sealed record RunResponse(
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
    // Why Harness ended the run early, beyond its status: "step_limit" or null.
    string? StopReason,
    // True for a turn Harness started itself (a timer, a background job's notice, a subagent's report: ConversationWakes),
    // whose opening user message Harness wrote; omitted for every other run.
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Wake = false,
    // Set while the run is paused for its provider (docs/providers.md#provider-outages); omitted otherwise.
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] RunProviderWait? ProviderWait = null)
{
    /// <summary>The wake flag of the run row aliased <paramref name="alias"/>: column offset + 19 of every run reader.
    /// A wake turn is known by its request ID (ConversationWakes writes <c>wake:…</c>; ContextInjections reads the same).</summary>
    internal static string WakeSql(string alias) => $"COALESCE({alias}.request_id LIKE 'wake:%', FALSE)";

    // The run's pause, as one JSON column read after the wake flag (column offset + 20) by the readers that show it.
    internal const string ProviderWaitSql = """
        CASE WHEN runs.provider_wait_since IS NULL THEN NULL ELSE jsonb_build_object(
            'since', runs.provider_wait_since,
            'resuming', runs.provider_wait_resume_at IS NOT NULL,
            'outageSince', (SELECT outage.since FROM provider_outages outage WHERE outage.provider_id = runs.provider_id),
            'nextAttemptAt', (SELECT outage.next_attempt_at FROM provider_outages outage WHERE outage.provider_id = runs.provider_id),
            'failure', (SELECT outage.failure FROM provider_outages outage WHERE outage.provider_id = runs.provider_id),
            'partialContent', runs.provider_wait_state #>> '{partial,content}',
            'partialReasoning', runs.provider_wait_state #>> '{partial,reasoning}')::text END
        """;

    internal static RunResponse Read(DbDataReader reader, int offset = 0, RunExecutionSettlement? settlement = null) => new(
        reader.GetGuid(offset),
        reader.GetGuid(offset + 1),
        reader.GetGuid(offset + 2),
        reader.GetString(offset + 3),
        reader.GetDateTime(offset + 4),
        reader.IsDBNull(offset + 5) ? null : reader.GetDateTime(offset + 5),
        reader.IsDBNull(offset + 6) ? null : reader.GetDateTime(offset + 6),
        reader.IsDBNull(offset + 7) ? null : ReadExecutionError(reader.GetString(offset + 7), settlement,
            reader.GetGuid(offset + 1), reader.GetGuid(offset + 2), reader.GetGuid(offset)),
        reader.IsDBNull(offset + 8) ? null : reader.GetInt64(offset + 8),
        reader.IsDBNull(offset + 9) ? null : reader.GetInt64(offset + 9),
        reader.IsDBNull(offset + 10) ? null : reader.GetInt64(offset + 10),
        reader.IsDBNull(offset + 11) ? null : reader.GetInt64(offset + 11),
        reader.IsDBNull(offset + 12) ? null : reader.GetInt64(offset + 12),
        ProviderTelemetryContract.DeserializeMetrics(
            reader.IsDBNull(offset + 13) ? null : reader.GetString(offset + 13)),
        reader.GetGuid(offset + 14), reader.GetString(offset + 15),
        reader.GetString(offset + 16),
        reader.IsDBNull(offset + 17) ? null : reader.GetString(offset + 17),
        reader.IsDBNull(offset + 18) ? null : reader.GetString(offset + 18),
        reader.GetBoolean(offset + 19),
        reader.FieldCount > offset + 20 && !reader.IsDBNull(offset + 20)
            ? ReadProviderWait(reader.GetString(offset + 20), settlement,
                reader.GetGuid(offset + 1), reader.GetGuid(offset + 2), reader.GetGuid(offset)) : null);

    private static RunProviderWait? ReadProviderWait(string json, RunExecutionSettlement? settlement,
        Guid ownerUserId, Guid conversationId, Guid runId)
    {
        var wait = JsonSerializer.Deserialize<RunProviderWait>(json, RunProviderWait.Json);
        if (wait is null || settlement is null) return wait;
        if (settlement.IsGenerationQuarantined(ownerUserId, conversationId, runId))
            return wait with { ExecutionCleanup = RunProviderWaitExecutionCleanup.Blocked };
        if (settlement.IsCleanupPending(ownerUserId, conversationId, runId))
            return wait with { ExecutionCleanup = RunProviderWaitExecutionCleanup.Pending };
        return wait;
    }

    internal static string ReadExecutionError(string error, RunExecutionSettlement? settlement,
        Guid ownerUserId, Guid conversationId, Guid runId)
    {
        // Old rows persisted the live warning. Render it as history once the exact run no longer owns a quarantine.
        var suffix = EndsWithDiagnostic(error, RunWorker.ForegroundCleanupHistory) ? RunWorker.ForegroundCleanupHistory
            : EndsWithDiagnostic(error, RunWorker.ForegroundCleanupWaiting) ? RunWorker.ForegroundCleanupWaiting : null;
        if (suffix is null) return error;
        var diagnostic = settlement?.IsGenerationQuarantined(ownerUserId, conversationId, runId) == true
            ? RunWorker.ForegroundCleanupWaiting : RunWorker.ForegroundCleanupHistory;
        return suffix == diagnostic ? error : string.Concat(error.AsSpan(0, error.Length - suffix.Length), diagnostic);
    }

    private static bool EndsWithDiagnostic(string error, string diagnostic) =>
        error.EndsWith(diagnostic, StringComparison.Ordinal)
        && (error.Length == diagnostic.Length || error[error.Length - diagnostic.Length - 1] == '\n');
}

// Provider recovery and prior-attempt cleanup are independent. The interrupted reply is kept for the resumed call.
internal sealed record RunProviderWait(
    [property: JsonPropertyName("since")] DateTimeOffset Since,
    [property: JsonPropertyName("resuming")] bool Resuming,
    [property: JsonPropertyName("outageSince")] DateTimeOffset? OutageSince,
    [property: JsonPropertyName("nextAttemptAt")] DateTimeOffset? NextAttemptAt,
    [property: JsonPropertyName("failure")] string? Failure,
    [property: JsonPropertyName("partialContent")] string? PartialContent,
    [property: JsonPropertyName("partialReasoning")] string? PartialReasoning,
    [property: JsonPropertyName("executionCleanup"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    RunProviderWaitExecutionCleanup? ExecutionCleanup = null)
{
    internal static readonly JsonSerializerOptions Json = new() { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };
}

[JsonConverter(typeof(JsonStringEnumConverter<RunProviderWaitExecutionCleanup>))]
internal enum RunProviderWaitExecutionCleanup
{
    [JsonStringEnumMemberName("pending")] Pending,
    [JsonStringEnumMemberName("blocked")] Blocked
}

// A row carries either its output (stdout, stderr) or, when a reader omits it
// (ToolOutputColumns), the output's UTF-8 sizes (stdoutBytes, stderrBytes).
internal sealed record ToolExecutionResponse(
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
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Stdout,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Stderr,
    string? Error,
    int? ExitCode,
    DateTime RequestedAt,
    DateTime? StartedAt,
    DateTime? CompletedAt,
    // An ask_user call's questions, in order.
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<UserQuestion>? Questions,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? StdoutBytes = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? StderrBytes = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Rewound = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] MovedCommandResponse? Background = null)
{
    /// <summary>Columns 0-19 as selected by the tool readers, column 20 the rewound flag and column 21
    /// <see cref="MovedCommandResponse"/>; with omitted output, columns 13-14 are NULL (stdout/stderr are
    /// NOT NULL in storage) and 22-23 hold their octet lengths.</summary>
    internal static ToolExecutionResponse Read(DbDataReader reader)
    {
        var executionId = reader.GetGuid(0);
        var providerToolName = reader.IsDBNull(9) ? null : reader.GetString(9);
        var status = reader.GetString(12);
        var outputOmitted = reader.IsDBNull(13);
        if (outputOmitted != reader.IsDBNull(14))
            throw new InvalidOperationException("Tool output columns must be omitted together.");
        return new(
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
            outputOmitted ? null : reader.GetString(13),
            outputOmitted ? null : reader.GetString(14),
            reader.IsDBNull(15) ? null : reader.GetString(15),
            reader.IsDBNull(16) ? null : reader.GetInt32(16),
            reader.GetDateTime(17),
            reader.IsDBNull(18) ? null : reader.GetDateTime(18),
            reader.IsDBNull(19) ? null : reader.GetDateTime(19),
            AskUserTool.ProjectQuestions(
                executionId,
                providerToolName,
                status,
                reader.IsDBNull(10) ? null : reader.GetString(10)),
            outputOmitted ? reader.GetInt32(22) : null,
            outputOmitted ? reader.GetInt32(23) : null,
            reader.GetBoolean(20),
            reader.IsDBNull(21) ? null : MovedCommandResponse.Read(reader.GetString(21)));
    }
}

/// <summary>How a command stands that moved to the background while its call ran (ForegroundCommands). The call's own row
/// keeps the receipt its model was given.</summary>
internal sealed record MovedCommandResponse(string Status, int? ExitCode, DateTime? CompletedAt)
{
    /// <summary>Column 21 of the tool readers: the job of that command, whose ID is the call's.</summary>
    internal static string Sql(string alias) => $"""
        , (SELECT jsonb_build_object('Status', moved_job.status, 'ExitCode', moved_job.exit_code, 'CompletedAt', moved_job.completed_at)::text
            FROM exec_jobs moved_job WHERE moved_job.id = {alias}.id AND moved_job.moved)
        """;

    internal static MovedCommandResponse Read(string json)
    {
        var job = JsonSerializer.Deserialize<Row>(json)!;
        return new(job.Status, job.ExitCode, job.CompletedAt?.UtcDateTime);
    }

    private sealed record Row(string Status, int? ExitCode, DateTimeOffset? CompletedAt);
}

/// <summary>
/// Output columns for tool readers that may omit output (REST and SSE <c>includeOutput=false</c>).
/// Only succeeded rows that completed more than <see cref="InlineWindowSeconds"/> ago omit it:
/// every other status keeps output inline so groups that open by default (errors, work in
/// progress, recent completions within the browser's 30-second window plus clock skew) need no
/// read. A succeeded row's output is written once, by the running-to-succeeded transition
/// (RunWorker, SkillLookupDelivery and ConversationWakes all require status = 'running'); only
/// the startup migration bounding legacy oversized output rewrites it later. Output omitted
/// here and read later by ID (ToolOutputResponse) is therefore that row's output, and the
/// browser can keep it for the conversation's lifetime like any other loaded row.
/// </summary>
internal static class ToolOutputColumns
{
    internal const int InlineWindowSeconds = 120;

    private static string Omitted(string alias, bool transactionTime) =>
        $"({alias}.status = 'succeeded' AND {alias}.completed_at < {(transactionTime ? "transaction_timestamp()" : "statement_timestamp()")} - interval '{InlineWindowSeconds} seconds')";

    /// <summary>Columns 13-14 (stdout, stderr).</summary>
    internal static string Output(string alias, bool include, bool transactionTime = false) => include
        ? $"{alias}.stdout, {alias}.stderr"
        : $"CASE WHEN {Omitted(alias, transactionTime)} THEN NULL ELSE {alias}.stdout END, CASE WHEN {Omitted(alias, transactionTime)} THEN NULL ELSE {alias}.stderr END";

    // The live byte preflight must measure exactly the same omitted/inline policy.
    internal static string Bytes(string alias, bool include, bool transactionTime = false) => include
        ? $"octet_length({alias}.stdout)+octet_length({alias}.stderr)"
        : $"CASE WHEN {Omitted(alias, transactionTime)} THEN 0 ELSE octet_length({alias}.stdout)+octet_length({alias}.stderr) END";

    /// <summary>Columns 22-23 (UTF-8 sizes of stdout, stderr; octet_length reads the stored length).</summary>
    internal static string Sizes(string alias, bool include) =>
        include ? "" : $", octet_length({alias}.stdout), octet_length({alias}.stderr)";
}

internal sealed record ToolOutputResponse(Guid Id, string Stdout, string Stderr);

internal sealed record CompactionTextResponse(Guid Id, string ArchiveContent, string RecentContent, IReadOnlyList<ToolResultSummary> ToolResults);

internal sealed record ToolResultSummary(Guid ToolExecutionId, string ToolName, string Summary);

/// <summary>
/// One time that Harness shortened what the agent works with. <c>CutoffKind</c> <c>tool_results</c> is a maintenance pass that
/// replaced single tool results by summaries (ToolPairCompactionMaintenance): its ID is the first of those calls, its usage
/// their size in bytes. <c>SummaryBytes</c> is the size of the summary, whose text has its own read; null without one.
/// </summary>
internal sealed record ConversationCompactionResponse(
    Guid Id, Guid ConversationId, Guid? ParentCompactionId, Guid? TriggerRunId,
    string Status, string CutoffKind, Guid CutoffSourceId,
    long SourceUnitCount, long SourceUsage, long? OutputUsage,
    long? ContextUsageBefore, long? ContextUsageAfter, long? ContextUsageMaximum,
    string ContextUsageUnit,
    int? SummaryBytes, string? Error,
    DateTime CreatedAt, DateTime? CompletedAt,
    string ProviderName, string ProviderModel, bool Active)
{
    /// <summary>The conversation's newest rows (@conversation_id, @owner_user_id) as <see cref="Read"/> takes them: at most
    /// <paramref name="limit"/> of each kind, so the caller limits and orders the result again. <paramref name="filter"/> is over
    /// <c>cc.id</c>, <c>cc.created_at</c> and <c>cc.status</c>; <paramref name="order"/> comes before the time. A filter that leaves out
    /// all but one of the newest rows says so in <paramref name="until"/>, the time of that one, so only the passes of one page are read.</summary>
    internal static string RowsSql(string limit, string filter = "TRUE", string order = "active DESC", string until = "'infinity'") => $"""
        (SELECT cc.id, cc.conversation_id, cc.parent_compaction_id, cc.trigger_run_id,
                cc.status, cc.cutoff_kind, cc.cutoff_source_id,
                cc.source_unit_count::bigint, cc.source_rendered_tokens::bigint, cc.output_rendered_tokens::bigint,
                cc.context_tokens_before::bigint, cc.context_tokens_after::bigint, cc.context_maximum_tokens::bigint, cc.context_usage_unit,
                octet_length(cc.content)+octet_length(cc.recent_content), cc.error, cc.created_at, cc.completed_at,
                cc.provider_name, cc.provider_model,
                {ActiveSql} AS active
         FROM conversation_compactions cc
         WHERE cc.conversation_id=@conversation_id AND cc.owner_user_id=@owner_user_id AND {filter}
         ORDER BY {order}, cc.created_at DESC, cc.id DESC LIMIT {limit})
        UNION ALL
        SELECT pass.id, @conversation_id, NULL::uuid, NULL::uuid, 'succeeded', 'tool_results', pass.id,
               pass.results, COALESCE(pass.before,0), NULL::bigint, pass.before, CASE WHEN pass.after<pass.before THEN pass.after END, NULL::bigint, 'utf8_bytes',
               pass.after::integer, NULL::text, pass.created_at, pass.created_at, '', '', FALSE
        FROM (
            SELECT cc.id, cc.created_at, cc.results, cc.after, cc.before FROM (
                SELECT (array_agg(tool.id ORDER BY tool.requested_at, tool.id))[1] AS id, tool.provider_pair_summarized_at AS created_at,
                       'succeeded' AS status, count(*) AS results, sum(octet_length(tool.provider_pair_summary))::bigint AS after,
                       -- Unknown once the first of the original texts is retired.
                       CASE WHEN bool_and(tool.raw_payload_retired_at IS NULL)
                            THEN sum(octet_length(tool.provider_arguments_json)::bigint+octet_length(tool.provider_result_content))::bigint END AS before
                FROM (SELECT DISTINCT provider_pair_summarized_at AS created_at FROM tool_executions
                      WHERE conversation_id=@conversation_id AND provider_pair_summarized_at<={until}
                      ORDER BY created_at DESC LIMIT {limit}+1) newest
                JOIN tool_executions tool ON tool.conversation_id=@conversation_id AND tool.provider_pair_summarized_at=newest.created_at
                WHERE tool.owner_user_id=@owner_user_id
                GROUP BY tool.provider_pair_summarized_at
            ) cc
            WHERE {filter}
            ORDER BY cc.created_at DESC, cc.id DESC LIMIT {limit}
        ) pass
        """;

    /// <summary>An execution scope works with this summary now.</summary>
    internal const string ActiveSql = "EXISTS (SELECT 1 FROM execution_scopes scope WHERE scope.active_compaction_id=cc.id)";

    /// <summary>The passes of a conversation without its other tool calls.</summary>
    internal const string SchemaSql = """
        CREATE INDEX IF NOT EXISTS tool_executions_summarized_idx ON tool_executions(conversation_id, provider_pair_summarized_at)
            WHERE provider_pair_summarized_at IS NOT NULL;
        """;

    internal static ConversationCompactionResponse Read(
        DbDataReader reader) => new(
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
        reader.IsDBNull(14) ? null : reader.GetInt32(14),
        reader.IsDBNull(15) ? null : reader.GetString(15),
        reader.GetDateTime(16),
        reader.IsDBNull(17) ? null : reader.GetDateTime(17),
        reader.GetString(18), reader.GetString(19), reader.GetBoolean(20));
}
