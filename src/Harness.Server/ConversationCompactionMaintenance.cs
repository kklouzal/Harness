using System.Security.Cryptography;
using System.Text.Json;
using Npgsql;
using NpgsqlTypes;

internal sealed class ConversationCompactionMaintenance(
    IConfiguration configuration,
    CompactionPolicySettings settings,
    ProviderAdapterCatalog providerAdapters,
    ProviderCompactionService compactionService,
    AssistantDeltaBroadcaster deltaBroadcaster,
    ILogger<ConversationCompactionMaintenance> logger)
{
    private const string InterruptedError =
        "Conversation compaction was interrupted before it completed.";
    private readonly string _connectionString = configuration.GetConnectionString("Postgres")
        ?? throw new InvalidOperationException(
            "Required configuration 'ConnectionStrings:Postgres' is missing or empty.");

    internal async Task TryMaintainConversationAsync(
        Guid ownerUserId,
        Guid conversationId,
        Guid triggerRunId,
        ProviderConfig contextProvider,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(contextProvider);
        if (contextProvider.OwnerUserId != ownerUserId)
            throw new ArgumentException(
                "The context provider snapshot must belong to the conversation owner.",
                nameof(contextProvider));

        Guid? pendingId = null;
        try
        {
            var loaded = await LoadAsync(
                ownerUserId, conversationId, triggerRunId, cancellationToken);
            if (loaded is null) return;
            var projected = ConversationCompactionProjection.Apply(
                loaded.Messages, loaded.Tools, loaded.ActiveCompaction);
            var groups = ConversationCompactionProjection.BuildGroups(
                projected.Messages, projected.Tools);
            if (groups.Count < 2) return;

            var hasExactMetrics = providerAdapters.TryResolveCapability<IProviderPromptMetricsCapability>(
                contextProvider.Type, out var promptMetrics);
            var usesNativeStoragePressure = !hasExactMetrics
                && providerAdapters.GetDescriptor(contextProvider.Type)
                    .Supports(ProviderCapabilities.NativeContinuation);
            if (!hasExactMetrics && !usesNativeStoragePressure) return;

            var usageUnit = hasExactMetrics ? "tokens" : "utf8_bytes";
            int contextMaximum;
            int currentUsage;
            int baseline;
            if (hasExactMetrics)
            {
                var metadata = ProviderResultContract.Validate(
                    await promptMetrics!.GetMetadataAsync(contextProvider, cancellationToken));
                if (metadata.Capability.ContextMaximum is not int maximum) return;
                contextMaximum = maximum;
                currentUsage = ProviderResultContract.ValidatePromptTokenCount(
                    await promptMetrics.CountPromptTokensAsync(
                        contextProvider,
                        HarnessTranscript.CreateCompacted(
                            loaded.SystemPrompt, loaded.ActiveCompaction?.Content,
                            projected.Messages, projected.Tools),
                        cancellationToken));
                baseline = ProviderResultContract.ValidatePromptTokenCount(
                    await promptMetrics.CountPromptTokensAsync(
                        contextProvider, HarnessTranscript.Create("", []), cancellationToken));
            }
            else
            {
                contextMaximum = HarnessProviderLimits.MaxAggregateContextContentBytes;
                currentUsage = MeasureUtf8(
                    HarnessTranscript.CreateCompacted(
                        loaded.SystemPrompt, loaded.ActiveCompaction?.Content,
                        projected.Messages, projected.Tools));
                baseline = MeasureUtf8(HarnessTranscript.Create("", []));
            }
            if (currentUsage < ConversationCompactionPlanner.TriggerTokens(
                    contextMaximum, settings.TriggerPercentage))
                return;

            var units = new List<ContextUnit>(groups.Count);
            foreach (var group in groups)
            {
                var groupTranscript = HarnessTranscript.Create(
                    "", group.Messages, group.Tools);
                var count = hasExactMetrics
                    ? ProviderResultContract.ValidatePromptTokenCount(
                        await promptMetrics!.CountPromptTokensAsync(
                            contextProvider, groupTranscript, cancellationToken))
                    : MeasureUtf8(groupTranscript);
                units.Add(new ContextUnit(
                    group.SourceId,
                    group.Kind,
                    group.CreatedAt,
                    group.Kind == ConversationCompactionProjection.RunKind
                        && group.SourceId == triggerRunId,
                    [],
                    Math.Max(0, count - baseline)));
            }

            var configuredProtectedSuffix = hasExactMetrics
                ? settings.ProtectedSuffixTokens
                : (int)Math.Min(
                    int.MaxValue, (long)settings.ProtectedSuffixTokens * 4);
            var cut = ConversationCompactionPlanner.Plan(
                units,
                currentUsage,
                contextMaximum,
                settings.TriggerPercentage,
                ConversationCompactionPlanner.EffectiveProtectedSuffix(
                    configuredProtectedSuffix, contextMaximum));
            if (cut is null) return;
            var compactableGroups = groups.Take(cut.Prefix.Count).ToArray();
            if (!compactableGroups.Select(group => (group.Kind, group.SourceId))
                    .SequenceEqual(cut.Prefix.Select(unit => (unit.Kind, unit.Id))))
                throw new InvalidOperationException(
                    "Conversation compaction groups did not match the planned prefix.");

            var compactionProvider = await compactionService.ResolveProviderAsync(cancellationToken);
            var compactionAdmission = await compactionService
                .GetConversationSummaryAdmissionAsync(
                    compactionProvider, cancellationToken);
            var preparedPrefix = await PrepareLargestPrefixAsync(
                loaded.ActiveCompaction?.Content,
                compactableGroups,
                compactionProvider,
                compactionAdmission,
                cancellationToken);
            if (preparedPrefix is null) return;
            var compactedGroups = compactableGroups
                .Take(preparedPrefix.GroupCount)
                .ToArray();

            var sourceMessages = compactedGroups.SelectMany(group => group.Messages).ToArray();
            var sourceTools = compactedGroups.SelectMany(group => group.Tools).ToArray();
            var cutoffGroup = compactedGroups[^1];
            var sourceUsage = SumUsage(
                cut.Prefix.Take(preparedPrefix.GroupCount));
            pendingId = Guid.NewGuid();
            var sourceDigest = DigestSource(
                loaded.ActiveCompaction, sourceMessages, sourceTools);
            await BeginAsync(
                pendingId.Value,
                ownerUserId,
                conversationId,
                loaded.ActiveCompaction?.Id,
                triggerRunId,
                cutoffGroup,
                compactedGroups.Length,
                sourceUsage,
                sourceDigest,
                currentUsage,
                contextMaximum,
                usageUnit,
                compactionProvider,
                cancellationToken);
            deltaBroadcaster.NotifyDurableStateChanged(ownerUserId, conversationId);

            var summary = await compactionService.SummarizePreparedConversationAsync(
                compactionProvider, preparedPrefix.Summary, cancellationToken);
            var nextCompaction = new ActiveConversationCompaction(
                pendingId.Value, cutoffGroup.Kind, cutoffGroup.SourceId, summary);
            var nextProjected = ConversationCompactionProjection.Apply(
                loaded.Messages, loaded.Tools, nextCompaction);
            var nextTranscript = HarnessTranscript.CreateCompacted(
                loaded.SystemPrompt,
                summary,
                nextProjected.Messages,
                nextProjected.Tools);
            var afterUsage = hasExactMetrics
                ? ProviderResultContract.ValidatePromptTokenCount(
                    await promptMetrics!.CountPromptTokensAsync(
                        contextProvider, nextTranscript, cancellationToken))
                : MeasureUtf8(nextTranscript);
            async Task<int> MeasureSummaryUsageAsync(string content)
            {
                var summaryOnlyUsage = hasExactMetrics
                    ? ProviderResultContract.ValidatePromptTokenCount(
                        await promptMetrics!.CountPromptTokensAsync(
                            contextProvider,
                            HarnessTranscript.Create(
                                "", [("user", HarnessTranscript.ConversationSummaryPrefix + content)]),
                            cancellationToken))
                    : MeasureUtf8(HarnessTranscript.Create(
                        "", [("user", HarnessTranscript.ConversationSummaryPrefix + content)]));
                return Math.Max(0, summaryOnlyUsage - baseline);
            }

            var summaryUsage = await MeasureSummaryUsageAsync(summary);
            var priorSummaryUsage = loaded.ActiveCompaction is null
                ? 0
                : await MeasureSummaryUsageAsync(loaded.ActiveCompaction.Content);
            var replacedUsage = checked(sourceUsage + priorSummaryUsage);
            if (afterUsage >= currentUsage
                || !ToolPairCompactionMaintenance.ProvidesUsefulSavings(
                    replacedUsage, summaryUsage))
                throw new CompactionProviderUnavailableException(
                    "Conversation summary did not reduce context enough.");

            await CompleteAsync(
                pendingId.Value,
                ownerUserId,
                conversationId,
                loaded.ActiveCompaction?.Id,
                summary,
                summaryUsage,
                afterUsage,
                cancellationToken);
            deltaBroadcaster.NotifyDurableStateChanged(ownerUserId, conversationId);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            if (pendingId.HasValue)
                await TryFailInterruptedAsync(
                    pendingId.Value, ownerUserId, conversationId);
            throw;
        }
        catch (Exception exception)
        {
            logger.LogWarning(
                exception,
                "Conversation {ConversationId} could not be compacted; verbatim context was retained",
                conversationId);
            if (pendingId.HasValue)
            {
                await TryFailAsync(
                    pendingId.Value, ownerUserId, conversationId,
                    "Conversation compaction failed; verbatim context was retained.");
            }
        }
    }

    private async Task<LoadedConversation?> LoadAsync(
        Guid ownerUserId,
        Guid conversationId,
        Guid triggerRunId,
        CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT a.system_prompt,
                   cc.id, cc.cutoff_kind, cc.cutoff_source_id, cc.content
            FROM conversations c
            INNER JOIN agents a ON a.id = c.agent_id AND a.owner_user_id = c.owner_user_id
            INNER JOIN runs r ON r.id = @run_id AND r.conversation_id = c.id
                             AND r.owner_user_id = c.owner_user_id AND r.status = 'running'
            LEFT JOIN conversation_compactions cc
                ON cc.id = c.active_compaction_id
               AND cc.owner_user_id = c.owner_user_id
               AND cc.conversation_id = c.id
               AND cc.status = 'succeeded'
            WHERE c.id = @conversation_id AND c.owner_user_id = @owner_user_id;

            SELECT id, run_id, run_sequence, role, content, created_at
            FROM messages
            WHERE conversation_id = @conversation_id AND owner_user_id = @owner_user_id
            ORDER BY created_at, id;

            SELECT id, run_id, run_sequence, provider_call_id, provider_tool_name,
                   provider_arguments_json, provider_result_content, provider_pair_summary,
                   provider_turn_id, assistant_message_id, requested_at
            FROM tool_executions
            WHERE conversation_id = @conversation_id AND owner_user_id = @owner_user_id
              AND status NOT IN ('pending', 'running')
              AND provider_tool_name IS NOT NULL
              AND (provider_arguments_json IS NOT NULL OR raw_payload_retired_at IS NOT NULL)
              AND (provider_result_content IS NOT NULL OR provider_pair_summary IS NOT NULL)
              AND provider_turn_id IS NOT NULL
            ORDER BY requested_at, id;
            """;
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("run_id", triggerRunId);
        command.Parameters.AddWithValue("conversation_id", conversationId);
        command.Parameters.AddWithValue("owner_user_id", ownerUserId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        var systemPrompt = reader.GetString(0);
        var active = reader.IsDBNull(1) ? null : new ActiveConversationCompaction(
            reader.GetGuid(1), reader.GetString(2), reader.GetGuid(3), reader.GetString(4));

        var messages = new List<HarnessDurableMessage>();
        await reader.NextResultAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            messages.Add(new HarnessDurableMessage(
                reader.GetGuid(0), reader.IsDBNull(1) ? null : reader.GetGuid(1),
                reader.IsDBNull(2) ? null : reader.GetInt32(2), reader.GetString(3),
                reader.GetString(4), reader.GetDateTime(5)));

        var tools = new List<HarnessDurableToolExecution>();
        await reader.NextResultAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var pairSummary = reader.IsDBNull(7) ? null : reader.GetString(7);
            tools.Add(new HarnessDurableToolExecution(
                reader.GetGuid(0), reader.GetGuid(1), reader.GetInt32(2), reader.GetString(3),
                reader.GetString(4),
                pairSummary is null ? reader.GetString(5) : HarnessTranscript.SummaryDerivedArguments(),
                pairSummary ?? reader.GetString(6), pairSummary is not null,
                reader.GetGuid(8), reader.IsDBNull(9) ? null : reader.GetGuid(9),
                reader.GetDateTime(10)));
        }
        return new LoadedConversation(systemPrompt, active, messages, tools);
    }

    private async Task BeginAsync(
        Guid id,
        Guid ownerUserId,
        Guid conversationId,
        Guid? parentId,
        Guid triggerRunId,
        ConversationHistoryGroup cutoff,
        int sourceUnitCount,
        int sourceUsage,
        string sourceDigest,
        int beforeTokens,
        int contextMaximum,
        string usageUnit,
        ProviderConfig provider,
        CancellationToken cancellationToken)
    {
        const string sql = """
            UPDATE conversation_compactions
            SET status = 'failed', completed_at = clock_timestamp(),
                error = 'Conversation compaction was interrupted before it completed.'
            WHERE owner_user_id = @owner AND conversation_id = @conversation
              AND status = 'pending';

            INSERT INTO conversation_compactions (
                id, owner_user_id, conversation_id, parent_compaction_id, trigger_run_id,
                status, cutoff_kind, cutoff_source_id, cutoff_created_at,
                source_unit_count, source_rendered_tokens, source_digest,
                model, context_tokens_before, context_maximum_tokens, context_usage_unit,
                provider_id, provider_name, provider_type, provider_base_url,
                provider_model, provider_configuration, provider_request_timeout_seconds)
            VALUES (
                @id, @owner, @conversation, @parent, @run,
                'pending', @cutoff_kind, @cutoff_source_id, @cutoff_created_at,
                @source_unit_count, @source_rendered_tokens, @source_digest,
                @model, @before_tokens, @context_maximum, @usage_unit,
                @provider_id, @provider_name, @provider_type, @provider_base_url,
                @provider_model, @provider_configuration::jsonb, @provider_timeout);
            """;
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("owner", ownerUserId);
        command.Parameters.AddWithValue("conversation", conversationId);
        command.Parameters.AddWithValue("parent", (object?)parentId ?? DBNull.Value);
        command.Parameters.AddWithValue("run", triggerRunId);
        command.Parameters.AddWithValue("cutoff_kind", cutoff.Kind);
        command.Parameters.AddWithValue("cutoff_source_id", cutoff.SourceId);
        command.Parameters.AddWithValue("cutoff_created_at", cutoff.CreatedAt);
        command.Parameters.AddWithValue("source_unit_count", sourceUnitCount);
        command.Parameters.AddWithValue("source_rendered_tokens", sourceUsage);
        command.Parameters.AddWithValue("source_digest", sourceDigest);
        command.Parameters.AddWithValue("model", provider.Model);
        command.Parameters.AddWithValue("before_tokens", beforeTokens);
        command.Parameters.AddWithValue("context_maximum", contextMaximum);
        command.Parameters.AddWithValue("usage_unit", usageUnit);
        command.Parameters.AddWithValue("provider_id", provider.Id);
        command.Parameters.AddWithValue("provider_name", provider.Name);
        command.Parameters.AddWithValue("provider_type", provider.Type);
        command.Parameters.AddWithValue("provider_base_url", (object?)provider.BaseUrl?.AbsoluteUri ?? DBNull.Value);
        command.Parameters.AddWithValue("provider_model", provider.Model);
        command.Parameters.Add(new NpgsqlParameter("provider_configuration", NpgsqlDbType.Jsonb)
        {
            Value = (object?)provider.ConfigurationJson ?? DBNull.Value
        });
        command.Parameters.AddWithValue("provider_timeout", (int)provider.RequestTimeout.TotalSeconds);
        await command.ExecuteNonQueryAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    private async Task CompleteAsync(
        Guid id,
        Guid ownerUserId,
        Guid conversationId,
        Guid? expectedParentId,
        string summary,
        int outputUsage,
        int afterTokens,
        CancellationToken cancellationToken)
    {
        const string sql = """
            UPDATE conversation_compactions
            SET status = 'succeeded', content = @summary,
                output_rendered_tokens = @output_tokens,
                context_tokens_after = @after_tokens,
                completed_at = clock_timestamp()
            WHERE id = @id AND owner_user_id = @owner
              AND conversation_id = @conversation AND status = 'pending';

            UPDATE conversations
            SET active_compaction_id = @id,
                provider_continuation_id = NULL,
                provider_continuation_fingerprint = NULL
            WHERE id = @conversation AND owner_user_id = @owner
              AND active_compaction_id IS NOT DISTINCT FROM @parent;
            """;
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("owner", ownerUserId);
        command.Parameters.AddWithValue("conversation", conversationId);
        command.Parameters.AddWithValue("parent", (object?)expectedParentId ?? DBNull.Value);
        command.Parameters.AddWithValue("summary", summary);
        command.Parameters.AddWithValue("output_tokens", outputUsage);
        command.Parameters.AddWithValue("after_tokens", afterTokens);
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 2)
            throw new InvalidOperationException(
                "Conversation compaction was no longer current when it completed.");
        await transaction.CommitAsync(cancellationToken);
    }

    private async Task FailAsync(
        Guid id,
        Guid ownerUserId,
        Guid conversationId,
        string error,
        CancellationToken cancellationToken)
    {
        const string sql = """
            UPDATE conversation_compactions
            SET status = 'failed', error = @error, completed_at = clock_timestamp()
            WHERE id = @id AND owner_user_id = @owner
              AND conversation_id = @conversation AND status = 'pending';
            """;
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("owner", ownerUserId);
        command.Parameters.AddWithValue("conversation", conversationId);
        command.Parameters.AddWithValue("error", error);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private async Task TryFailInterruptedAsync(
        Guid id,
        Guid ownerUserId,
        Guid conversationId) =>
        await TryFailAsync(id, ownerUserId, conversationId, InterruptedError);

    private async Task TryFailAsync(
        Guid id,
        Guid ownerUserId,
        Guid conversationId,
        string error)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await FailAsync(id, ownerUserId, conversationId, error, timeout.Token);
            deltaBroadcaster.NotifyDurableStateChanged(ownerUserId, conversationId);
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception,
                "Could not mark conversation compaction {CompactionId} failed", id);
        }
    }

    private async Task<PreparedPrefix?> PrepareLargestPrefixAsync(
        string? priorSummary,
        IReadOnlyList<ConversationHistoryGroup> groups,
        ProviderConfig provider,
        ConversationSummaryAdmission admission,
        CancellationToken cancellationToken)
    {
        if (groups.Count == 0) return null;

        async Task<PreparedConversationSummary?> TryPrepareAsync(int groupCount)
        {
            var selected = groups.Take(groupCount).ToArray();
            var transcript = HarnessTranscript.Create(
                "",
                selected.SelectMany(group => group.Messages).ToArray(),
                selected.SelectMany(group => group.Tools).ToArray());
            return await compactionService.TryPrepareConversationAsync(
                provider,
                new ConversationSummarySource(priorSummary, transcript),
                admission,
                cancellationToken);
        }

        var full = await TryPrepareAsync(groups.Count);
        if (full is not null) return new PreparedPrefix(groups.Count, full);

        var lower = 1;
        var upper = groups.Count - 1;
        PreparedPrefix? best = null;
        while (lower <= upper)
        {
            var candidateCount = lower + (upper - lower) / 2;
            var candidate = await TryPrepareAsync(candidateCount);
            if (candidate is null)
            {
                upper = candidateCount - 1;
            }
            else
            {
                best = new PreparedPrefix(candidateCount, candidate);
                lower = candidateCount + 1;
            }
        }
        return best;
    }

    private static int SumUsage(IEnumerable<ContextUnit> units)
    {
        var total = 0;
        foreach (var unit in units) total = checked(total + unit.RenderedTokens);
        return total;
    }

    private static string DigestSource(
        ActiveConversationCompaction? active,
        IReadOnlyList<HarnessDurableMessage> messages,
        IReadOnlyList<HarnessDurableToolExecution> tools)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new
        {
            parent = active is null ? null : new { active.Id, active.Content },
            messages = messages.Select(message => new
            {
                message.Id,
                message.RunId,
                message.RunSequence,
                message.Role,
                message.Content
            }),
            tools = tools.Select(tool => new
            {
                tool.Id,
                tool.RunId,
                tool.RunSequence,
                tool.CallId,
                tool.ToolName,
                tool.ArgumentsJson,
                tool.ResultContent,
                tool.IsSummary,
                tool.TurnGroupId,
                tool.AssistantMessageId
            })
        });
        return Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    }

    private static int MeasureUtf8(IReadOnlyList<HarnessMessage> messages)
    {
        var total = 0;
        foreach (var message in messages)
        {
            total = SaturatingAdd(total, message.Content);
            total = SaturatingAdd(total, message.ToolCallId);
            foreach (var call in message.ToolCalls)
            {
                total = SaturatingAdd(total, call.CallId);
                total = SaturatingAdd(total, call.Name);
                total = SaturatingAdd(total, call.ArgumentsJson);
            }
        }
        return total;
    }

    private static int SaturatingAdd(int total, string? value)
    {
        if (value is null) return total;
        var bytes = System.Text.Encoding.UTF8.GetByteCount(value);
        return bytes > int.MaxValue - total ? int.MaxValue : total + bytes;
    }

    private sealed record LoadedConversation(
        string SystemPrompt,
        ActiveConversationCompaction? ActiveCompaction,
        IReadOnlyList<HarnessDurableMessage> Messages,
        IReadOnlyList<HarnessDurableToolExecution> Tools);

    private sealed record PreparedPrefix(
        int GroupCount,
        PreparedConversationSummary Summary);
}
