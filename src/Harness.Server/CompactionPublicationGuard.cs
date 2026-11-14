using System.Security.Cryptography;
using System.Text.Json;
using Npgsql;

internal static class CompactionPublicationGuard
{
    internal static async Task LockCloakCatalogAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid owner, Guid conversation, CancellationToken token)
    {
        // Management takes owner -> account -> binding before touching a
        // conversation; native fact writers take account -> binding -> child.
        // Fence even currently ineligible routes before the conversation lock.
        // Channel account type is fixed at creation by the management API. The
        // owner fence also prevents a new/rebound management route appearing
        // between this predicate read and publication.
        const string sql = """
            SELECT id FROM users WHERE id=@owner FOR NO KEY UPDATE;
            SELECT account.id FROM channel_accounts account
            WHERE account.type='cloak' AND EXISTS (
                SELECT 1 FROM channel_bindings binding
                WHERE binding.owner_user_id=@owner AND binding.account_id=account.id
                  AND (binding.conversation_id=@conversation OR EXISTS (
                    SELECT 1 FROM channel_binding_subconversations child
                    WHERE child.owner_user_id=binding.owner_user_id AND child.binding_id=binding.id
                      AND child.conversation_id=@conversation)))
            ORDER BY account.id FOR SHARE;
            SELECT binding.id FROM channel_bindings binding
            WHERE binding.owner_user_id=@owner
              AND EXISTS (SELECT 1 FROM channel_accounts account WHERE account.id=binding.account_id
                AND account.type='cloak')
              AND (binding.conversation_id=@conversation OR EXISTS (
                SELECT 1 FROM channel_binding_subconversations child
                WHERE child.owner_user_id=binding.owner_user_id AND child.binding_id=binding.id
                  AND child.conversation_id=@conversation))
            ORDER BY binding.id FOR SHARE;
            SELECT id FROM channel_binding_subconversations
            WHERE owner_user_id=@owner AND conversation_id=@conversation
              AND EXISTS (SELECT 1 FROM channel_bindings binding JOIN channel_accounts account
                ON account.id=binding.account_id
                WHERE binding.id=channel_binding_subconversations.binding_id
                  AND binding.owner_user_id=@owner AND account.type='cloak')
            ORDER BY id FOR SHARE;
            """;
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("owner", owner);
        command.Parameters.AddWithValue("conversation", conversation);
        await using var reader = await command.ExecuteReaderAsync(token);
        do { while (await reader.ReadAsync(token)) { } } while (await reader.NextResultAsync(token));
    }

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
    internal static async Task<(string Fingerprint, bool CloakBound, bool LanguageTools, McpRunCatalog Mcp, bool NodeTools, bool SshTools, IReadOnlySet<string> DisabledTools, bool AudioTools, bool EbayTools)> ConfigurationAsync(
        string connectionString, Guid owner, Guid conversation, Guid contextProvider, CancellationToken token,
        NpgsqlTransaction? transaction = null, Guid? runId = null)
    {
        // A caller's transaction supplies the fence; otherwise one read-only snapshot of its own.
        await using var snapshot = transaction is null
            ? await OwnerDb.BeginAsync(connectionString, owner, token, System.Data.IsolationLevel.RepeatableRead) : null;
        var connection = snapshot?.Connection ?? transaction!.Connection!;
        var current = snapshot?.Transaction ?? transaction!;
        var fence = transaction is null ? "" : " FOR SHARE";
        var sql = $"""
            SELECT jsonb_build_object('chat',COALESCE(c.provider_id,harness_effective_chat_provider(c.owner_user_id)),
                'summary',d.effective_compaction_provider_id)::text
            FROM conversations c JOIN provider_defaults d ON d.owner_user_id IS NULL
            WHERE c.id=@conversation AND c.owner_user_id=@owner{(transaction is null ? "" : " FOR SHARE OF d")};
            SELECT jsonb_build_object('reserved',reserved_completion_tokens,
                'archive',archive_summary_target_characters,'recent',recent_summary_target_characters,
                'thinking',compaction_enable_thinking,'cache',compaction_prompt_caching,
                'goals',goal_ledger_mode)::text
            FROM runtime_settings WHERE singleton{fence};
            SELECT jsonb_build_object('id',p.id,'type',p.type,'url',p.base_url,
                'model',p.model,'enabled',p.enabled,'configuration',p.configuration)::text
            FROM providers p WHERE (p.owner_user_id IS NULL OR p.owner_user_id=@owner) AND (p.id=@context OR p.id=(
                SELECT effective_compaction_provider_id FROM provider_defaults WHERE owner_user_id IS NULL))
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
        // Tool definitions are part of exact prompt measurement. Reuse the
        // execution service's routing predicate so a channel/account change
        // cannot publish a summary counted with a different effective catalog.
        var bindings = await CloakToolService.ReadBindingsAsync(connection, current!, owner, conversation, token);
        parts.Add(JsonSerializer.Serialize(bindings));
        var languageTools = await LanguagePackStore.AnyInstalledAsync(connectionString, token, connection, current);
        if (languageTools) parts.Add("language-tools"); // Unchanged fingerprints while no pack is installed.
        // The run snapshot's MCP tools and instructions; unchanged fingerprints without MCP.
        var mcp = await McpRunCatalog.LoadAsync(connection, current, owner, conversation, runId, token);
        if (mcp.Fingerprint is { } mcpFingerprint) parts.Add("mcp:" + mcpFingerprint);
        var (defaultNode, nodeScope) = await NodeSelectionStore.ReadSnapshotAsync(connection, current, owner, conversation, runId, token);
        var nodeTools = await NodeSelectionStore.HasNodeToolsAsync(connection, current, owner, defaultNode, nodeScope, token);
        if (nodeTools) parts.Add("node-tools"); // Unchanged fingerprints without a reachable device.
        var sshTools = await SshStore.HasEnabledHostsAsync(connection, current, owner, token);
        if (sshTools) parts.Add("ssh-tools"); // Unchanged fingerprints without an SSH host.
        var audioTools = await AudioGenerationAvailability.ConfiguredAsync(connection, current, token);
        if (audioTools) parts.Add("audio-tools"); // Unchanged fingerprints without an audio default.
        var ebayTools = await EbaySettingsStore.ConfiguredAsync(connection, current, token);
        if (ebayTools) parts.Add("ebay-tools"); // Unchanged fingerprints without an enabled eBay keyset.
        var disabled = await ChannelToolSwitches.ReadSnapshotAsync(connection, current, owner, conversation, runId, token);
        if (disabled.Count > 0) parts.Add("disabled:" + string.Join(",", disabled.Order(StringComparer.Ordinal)));
        if (snapshot is not null) await snapshot.CommitAsync(token);
        return (Hash(parts), bindings.Count > 0, languageTools, mcp, nodeTools, sshTools, disabled, audioTools, ebayTools);
    }

    private static string Hash<T>(T value) => Convert.ToHexString(
        SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value))).ToLowerInvariant();
}
