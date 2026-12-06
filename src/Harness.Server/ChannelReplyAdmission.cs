using Npgsql;

/// <summary>Scores an otherwise unaddressed claimed message outside the binding and event locks.</summary>
internal sealed class ChannelReplyAdmission(
    IConfiguration configuration, VoiceSidechatAdmission sidechat, ILogger<ChannelReplyAdmission> logger)
{
    internal const string ModelReason = "model";
    internal const int MaxInferences = 2;
    internal static readonly TimeSpan DefaultTimeout = TimeSpan.FromMilliseconds(500);

    // Only the admission worker's wait states attest that the unchanged source was addressed.
    internal const string WaitingForModelSql = """
        (e.disposition IN ('waiting_for_active_run', 'waiting_for_steering_boundary', 'waiting_for_conversation_compaction',
                           'waiting_for_conversation_wake') AND e.disposition_detail='model') IS TRUE
        """;

    private readonly string _connectionString = configuration.GetConnectionString("Postgres")
        ?? throw new InvalidOperationException("Required configuration 'ConnectionStrings:Postgres' is missing or empty.");

    internal TimeSpan Timeout { get; } = configuration["Channels:Sidechat:LiveTimeoutMilliseconds"] is { } raw
        ? int.TryParse(raw, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var ms)
            && ms is >= 1 and <= 5_000 ? TimeSpan.FromMilliseconds(ms)
            : throw new InvalidOperationException("Channels:Sidechat:LiveTimeoutMilliseconds must be between 1 and 5000.")
        : DefaultTimeout;

    internal static bool CanScore(ChannelInboundReceipt receipt, bool bindingEnabled) =>
        bindingEnabled && receipt.Kind == "message" && receipt.ConversationKind == "group"
        && receipt.QuestionId is null && receipt.Content is not null
        && (receipt.ChannelMode == "text" && !CommandNames.TryParseInvocation(receipt.Content, out _, out _)
            || receipt.ChannelMode == "voice" && receipt.TurnRevision == 0 && receipt.VoiceOthersSpeaking.HasValue);

    internal static bool RecordedModelWake(string? disposition, string? detail) =>
        disposition is ("waiting_for_active_run" or "waiting_for_steering_boundary" or "waiting_for_conversation_compaction"
            or "waiting_for_conversation_wake") && detail == ModelReason;

    internal static bool HasRecordedModelWake(ChannelInboundReceipt receipt, Guid conversationId) =>
        receipt.RecordedModelWake && (receipt.RecordedConversationId is null || receipt.RecordedConversationId == conversationId);

    internal async Task<Verdict?> ScoreAsync(ChannelInboundReceipt receipt, Guid conversationId, CancellationToken cancellationToken)
    {
        if (HasRecordedModelWake(receipt, conversationId) || receipt.BindingId is not { } bindingId || !CanScore(receipt, receipt.SidechatEnabled))
            return null;

        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        bounded.CancelAfter(Timeout);
        ChannelReplySceneReader.Binding? binding = null;
        try
        {
            Candidate? candidate;
            await using (var ownerDb = await OwnerDb.ScopeAsync(_connectionString, receipt.OwnerUserId, bounded.Token))
                candidate = await ReadCandidateAsync(ownerDb.Connection, receipt, bindingId, conversationId, bounded.Token);
            if (candidate is null) return null;
            binding = candidate.Binding;
            if (ChannelAddressedTurns.AddressReason(receipt with { Content = candidate.Content }, binding.AgentName,
                receipt.ChannelMode == "text" ? binding.BotId : null) is not null)
                return null;

            var result = await sidechat.DecideAsync(receipt, bindingId, binding, candidate.Content, candidate.At, Timeout, bounded.Token);
            return new(conversationId, binding.AgentName, binding.AgentGender, result);
        }
        catch (OperationCanceledException) when (bounded.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            return binding is null ? null : new(conversationId, binding.AgentName, binding.AgentGender, new(false, "timeout"));
        }
        catch (Exception exception) when (exception is NpgsqlException or TimeoutException)
        {
            if (logger.IsEnabled(LogLevel.Warning))
                logger.LogWarning(exception, "The model scene for channel event {EventId} could not be read", receipt.Id);
            return binding is null ? null : new(conversationId, binding.AgentName, binding.AgentGender, new(false, "scene_unavailable"));
        }
    }

    private sealed record Candidate(ChannelReplySceneReader.Binding Binding, string Content, DateTime At);

    private static async Task<Candidate?> ReadCandidateAsync(NpgsqlConnection connection, ChannelInboundReceipt receipt,
        Guid bindingId, Guid conversationId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"""
            SELECT agent.name, rt.bot_id, agent.gender, e.content, COALESCE(e.occurred_at, e.created_at),
                   a.id, a.state_namespace, b.native_scope_id, b.native_conversation_id
            FROM channel_inbound_events e
            JOIN channel_bindings b ON b.id=e.binding_id AND b.owner_user_id=e.owner_user_id AND b.account_id=e.account_id
            JOIN channel_accounts a ON a.id=b.account_id
            JOIN agents agent ON agent.id=b.agent_id AND agent.owner_user_id=b.owner_user_id
            LEFT JOIN channel_account_runtime rt ON rt.account_id=b.account_id
            WHERE e.id=@event AND e.owner_user_id=@owner AND e.binding_id=@binding AND e.status='processing'
              AND e.attempt_count=@attempt AND e.turn_revision=@turn AND e.source_mutation_revision=@source
              AND e.content IS NOT NULL AND e.kind='message' AND e.conversation_kind='group' AND e.channel_mode=@mode
              AND b.multi_user AND b.require_agent_name AND b.sidechat_enabled AND b.channel_mode=@mode
              AND harness_channel_lineage_current(e.binding_id, e.route_generation, e.connection_generation)
              AND NOT (({WaitingForModelSql}) AND (e.conversation_id IS NULL OR e.conversation_id=@conversation));
            """, connection);
        command.Parameters.AddWithValue("owner", receipt.OwnerUserId);
        command.Parameters.AddWithValue("event", receipt.Id);
        command.Parameters.AddWithValue("binding", bindingId);
        command.Parameters.AddWithValue("conversation", conversationId);
        command.Parameters.AddWithValue("attempt", receipt.AttemptCount);
        command.Parameters.AddWithValue("turn", receipt.TurnRevision);
        command.Parameters.AddWithValue("source", receipt.SourceMutationRevision);
        command.Parameters.AddWithValue("mode", receipt.ChannelMode);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        var room = ChannelReplyRoster.Room(receipt.ChannelMode, reader.GetGuid(5), reader.GetGuid(6),
            reader.IsDBNull(7) ? null : reader.GetString(7), reader.GetString(8));
        return new(new(receipt.ChannelMode, reader.GetString(0), conversationId, reader.IsDBNull(1) ? null : reader.GetString(1),
            room, reader.IsDBNull(2) ? null : reader.GetString(2)), reader.GetString(3), reader.GetDateTime(4));
    }

    internal sealed record Verdict(Guid ConversationId, string AgentName, string? AgentGender, VoiceSidechatResult Outcome)
    {
        internal bool Admits => Outcome.Admits;
    }

    internal async Task RecordAsync(ChannelInboundReceipt receipt, Verdict verdict, bool responded, string? detail,
        CancellationToken cancellationToken)
    {
        try
        {
            await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, receipt.OwnerUserId, cancellationToken);
            await VoiceSidechatScoreStore.RecordAsync(ownerDb.Connection, receipt, verdict.Outcome, responded, detail, cancellationToken);
        }
        catch (Exception exception) when (exception is NpgsqlException or TimeoutException)
        {
            // The decision is authoritative in the inbox. This diagnostic must not replay it.
            if (logger.IsEnabled(LogLevel.Warning))
                logger.LogWarning(exception, "The live model decision of channel event {EventId} was not saved", receipt.Id);
        }
    }
}
