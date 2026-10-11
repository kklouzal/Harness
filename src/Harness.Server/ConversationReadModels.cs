using System.Data.Common;

// REST and the SSE snapshot expose the same fields. Keep the concrete row
// decoders here so additions cannot silently diverge between the two routes.
// Query ownership, scope, transactions and ordering stay with each caller.
internal sealed record MessageResponse(
    Guid Id, Guid ConversationId, Guid? RunId, int? RunSequence, string Role,
    string Content, DateTime CreatedAt, IReadOnlyList<AttachmentMetadata> Attachments, long? CompletionTokens = null)
{
    internal static MessageResponse Read(DbDataReader reader) => new(
        reader.GetGuid(0),
        reader.GetGuid(1),
        reader.IsDBNull(2) ? null : reader.GetGuid(2),
        reader.IsDBNull(3) ? null : reader.GetInt32(3),
        reader.GetString(4),
        reader.GetString(5),
        reader.GetDateTime(6), [], reader.IsDBNull(7) ? null : reader.GetInt64(7));
}

internal sealed record ReasoningMessageResponse(Guid Id, Guid ConversationId, Guid RunId, int RunSequence, string Content, DateTime CreatedAt)
{
    internal static ReasoningMessageResponse Read(DbDataReader reader) => new(
        reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(2), reader.GetInt32(3),
        reader.GetString(4), reader.GetDateTime(5));
}

// The reasoning list without its content (REST `includeContent=false`): the same ordered rows,
// with the content's UTF-8 octet count in place of the text. Content is read on demand by ID.
internal sealed record ReasoningMessageMetadataResponse(
    Guid Id, Guid ConversationId, Guid RunId, int RunSequence, int ContentBytes, DateTime CreatedAt)
{
    internal static ReasoningMessageMetadataResponse Read(DbDataReader reader) => new(
        reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(2), reader.GetInt32(3),
        reader.GetInt32(4), reader.GetDateTime(5));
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
    string? GoalLedgerError)
{
    internal static RunResponse Read(DbDataReader reader, int offset = 0) => new(
        reader.GetGuid(offset),
        reader.GetGuid(offset + 1),
        reader.GetGuid(offset + 2),
        reader.GetString(offset + 3),
        reader.GetDateTime(offset + 4),
        reader.IsDBNull(offset + 5) ? null : reader.GetDateTime(offset + 5),
        reader.IsDBNull(offset + 6) ? null : reader.GetDateTime(offset + 6),
        reader.IsDBNull(offset + 7) ? null : reader.GetString(offset + 7),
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
        reader.IsDBNull(offset + 18) ? null : reader.GetString(offset + 18));
}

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
    string Stdout,
    string Stderr,
    string? Error,
    int? ExitCode,
    DateTime RequestedAt,
    DateTime? StartedAt,
    DateTime? CompletedAt,
    UserQuestion? Question)
{
    internal static ToolExecutionResponse Read(DbDataReader reader)
    {
        var executionId = reader.GetGuid(0);
        var providerToolName = reader.IsDBNull(9) ? null : reader.GetString(9);
        var status = reader.GetString(12);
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
                reader.IsDBNull(10) ? null : reader.GetString(10)));
    }
}

internal sealed record ConversationCompactionResponse(
    Guid Id, Guid ConversationId, Guid? ParentCompactionId, Guid? TriggerRunId,
    string Status, string CutoffKind, Guid CutoffSourceId,
    long SourceUnitCount, long SourceUsage, long? OutputUsage,
    long? ContextUsageBefore, long? ContextUsageAfter, long? ContextUsageMaximum,
    string ContextUsageUnit,
    string? ArchiveContent, string? RecentContent, string? Error,
    DateTime CreatedAt, DateTime? CompletedAt,
    string ProviderName, string ProviderModel, bool Active)
{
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
        reader.IsDBNull(14) ? null : reader.GetString(14),
        reader.IsDBNull(15) ? null : reader.GetString(15),
        reader.IsDBNull(16) ? null : reader.GetString(16),
        reader.GetDateTime(17),
        reader.IsDBNull(18) ? null : reader.GetDateTime(18),
        reader.GetString(19), reader.GetString(20), reader.GetBoolean(21));
}
