using System.Security.Cryptography;
using System.Text.Json;
using Npgsql;

internal static class CompactionPublicationGuard
{
    internal static string PromptFingerprint(IReadOnlyList<HarnessMessage> messages, long epoch,
        string? reasoningEffort = null) => Hash(new
        {
            epoch,
            reasoningEffort,
            messages = messages.Select(message => new
            {
                message.Kind,
                message.Content,
                message.ReasoningContent,
                message.ReasoningSource,
                message.ToolCallId,
                message.GoalSystemRole,
                calls = message.ToolCalls.Select(call => new { call.CallId, call.Name, call.ArgumentsJson })
            })
        });

    internal static string SettingsFingerprint(RuntimeSettings settings) => Hash(new
    {
        settings.ReservedCompletionTokens,
        settings.ArchiveSummaryTargetCharacters,
        settings.RecentSummaryTargetCharacters,
        settings.CompactionEnableThinking,
        settings.CompactionPromptCaching,
        settings.GoalLedgerMode
    });

    // Database-only configuration fence. Name/order/timestamps/transport timing
    // are excluded: they are not part of the counted prompt or summary policy.
    internal static async Task<string> ConfigurationAsync(string connectionString,
        Guid owner, Guid conversation, Guid contextProvider, CancellationToken token,
        NpgsqlConnection? existing = null, NpgsqlTransaction? transaction = null)
    {
        await using var owned = existing is null ? new NpgsqlConnection(connectionString) : null;
        var connection = existing ?? owned!;
        if (owned is not null) await connection.OpenAsync(token);
        await using var snapshot = transaction is null
            ? await connection.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, token) : null;
        var current = transaction ?? snapshot;
        var fence = transaction is null ? "" : " FOR SHARE";
        var sql = $"""
            SELECT jsonb_build_object('chat',COALESCE(c.provider_id,d.default_chat_provider_id),
                'summary',d.default_compaction_provider_id)::text
            FROM conversations c JOIN provider_defaults d ON d.owner_user_id=c.owner_user_id
            WHERE c.id=@conversation AND c.owner_user_id=@owner{(transaction is null ? "" : " FOR SHARE OF d")};
            SELECT jsonb_build_object('reserved',reserved_completion_tokens,
                'archive',archive_summary_target_characters,'recent',recent_summary_target_characters,
                'thinking',compaction_enable_thinking,'cache',compaction_prompt_caching,
                'goals',goal_ledger_mode)::text
            FROM runtime_settings WHERE singleton{fence};
            SELECT jsonb_build_object('id',p.id,'type',p.type,'url',p.base_url,
                'model',p.model,'enabled',p.enabled,'configuration',p.configuration)::text
            FROM providers p WHERE p.owner_user_id=@owner AND (p.id=@context OR p.id=(
                SELECT default_compaction_provider_id FROM provider_defaults WHERE owner_user_id=@owner))
            ORDER BY p.id{fence};
            """;
        await using var command = new NpgsqlCommand(sql, connection, current);
        command.Parameters.AddWithValue("owner", owner);
        command.Parameters.AddWithValue("conversation", conversation);
        command.Parameters.AddWithValue("context", contextProvider);
        await using var reader = await command.ExecuteReaderAsync(token);
        var parts = new List<string>();
        do
        {
            while (await reader.ReadAsync(token)) parts.Add(reader.GetString(0));
        } while (await reader.NextResultAsync(token));
        await reader.DisposeAsync();
        if (snapshot is not null) await snapshot.CommitAsync(token);
        return Hash(parts);
    }

    private static string Hash<T>(T value) => Convert.ToHexString(
        SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value))).ToLowerInvariant();
}
