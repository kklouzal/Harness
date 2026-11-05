using System.Text.Json;
using Npgsql;
using NpgsqlTypes;

/// <summary>One voice moment (docs/channels.md, "Voice activity log"). Times are real-world (UTC).</summary>
/// <summary>Null owner: an observation of the connection, attributed to the binding owner of its address.</summary>
internal sealed record ChannelVoiceActivityEntry(
    Guid? OwnerUserId,
    Guid AccountId,
    string Kind,
    DateTime OccurredAt,
    string? ScopeId = null,
    string? ConversationId = null,
    string? NativeUserId = null,
    DateTime? EndedAt = null,
    string? NativeMessageId = null,
    Guid? RunId = null,
    Guid? OutboxId = null,
    object? Detail = null);

/// <summary>
/// A compact timeline of what happened in voice, for diagnosing a session after the fact: every
/// captured utterance (who, when they spoke, speech-to-text time, what Harness did with it; the
/// transcript stays in channel_inbound_events, linked by the native message ID), every spoken reply
/// (when the agent really started and stopped, the dead-air wait, chunks, synthesis time), every
/// rollback-and-combine, the bot attaching to and leaving rooms, receive repairs and voice key
/// changes. Rows are kept <see cref="RetentionDays"/> days. Recording is best effort: a write that
/// fails is logged and never affects voice.
/// </summary>
internal sealed class ChannelVoiceActivityLog(IConfiguration configuration, TimeProvider timeProvider,
    ILogger<ChannelVoiceActivityLog> logger)
{
    internal const int RetentionDays = 30;
    private const int PruneBatch = 5_000;
    internal static readonly string[] Kinds =
        ["utterance", "agent_speech", "supersede", "bot_attached", "bot_detached", "receive_repair", "key_update"];
    private readonly string _connectionString = configuration.GetConnectionString("Postgres")
        ?? throw new InvalidOperationException("Required configuration 'ConnectionStrings:Postgres' is missing or empty.");
    private static readonly JsonSerializerOptions DetailJson = new(JsonSerializerDefaults.Web);
    private long _lastWarningTimestamp = long.MinValue;

    internal static string SchemaSql => $"""
        CREATE TABLE IF NOT EXISTS channel_voice_activity (
            id uuid PRIMARY KEY,
            owner_user_id uuid NOT NULL REFERENCES users(id) ON DELETE CASCADE,
            account_id uuid NOT NULL REFERENCES channel_accounts(id) ON DELETE CASCADE,
            native_scope_id text,
            native_conversation_id text,
            kind text NOT NULL CHECK (kind IN ({string.Join(", ", Kinds.Select(kind => $"'{kind}'"))})),
            native_user_id text,
            occurred_at timestamp with time zone NOT NULL,
            ended_at timestamp with time zone,
            native_message_id text,
            run_id uuid,
            outbox_id uuid,
            detail jsonb NOT NULL DEFAULT '{"{}"}'::jsonb CHECK (octet_length(detail::text) <= 4096),
            created_at timestamp with time zone NOT NULL DEFAULT clock_timestamp());
        CREATE INDEX IF NOT EXISTS channel_voice_activity_created_idx ON channel_voice_activity (created_at);
        CREATE INDEX IF NOT EXISTS channel_voice_activity_account_time_idx
            ON channel_voice_activity (account_id, occurred_at);
        """;

    internal async Task RecordAsync(ChannelVoiceActivityEntry entry, CancellationToken cancellationToken)
    {
        try
        {
            var attributed = entry.OwnerUserId;
            if (attributed is null && entry.ConversationId is { } conversation)
                attributed = await ReadRoomOwnerAsync(entry.AccountId, entry.ScopeId, conversation, cancellationToken);
            // No enabled binding at this address with an owner who may hold channel state, so no owner it can be
            // private to: nothing is kept.
            if (attributed is not { } owner) return;
            await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, owner, cancellationToken);
            var connection = ownerDb.Connection;
            await using var command = new NpgsqlCommand("""
                INSERT INTO channel_voice_activity (id, owner_user_id, account_id, native_scope_id,
                    native_conversation_id, kind, native_user_id, occurred_at, ended_at, native_message_id,
                    run_id, outbox_id, detail)
                VALUES (gen_random_uuid(), @owner, @account, @scope, @conversation, @kind, @user, @occurred,
                    @ended, @message, @run, @outbox, @detail::jsonb);
                """, connection);
            command.Parameters.AddWithValue("owner", owner);
            command.Parameters.AddWithValue("account", entry.AccountId);
            command.Parameters.Add("scope", NpgsqlDbType.Text).Value = Bound(entry.ScopeId);
            command.Parameters.Add("conversation", NpgsqlDbType.Text).Value = Bound(entry.ConversationId);
            command.Parameters.AddWithValue("kind", entry.Kind);
            command.Parameters.Add("user", NpgsqlDbType.Text).Value = Bound(entry.NativeUserId);
            command.Parameters.AddWithValue("occurred", NpgsqlDbType.TimestampTz, entry.OccurredAt.ToUniversalTime());
            command.Parameters.Add("ended", NpgsqlDbType.TimestampTz).Value =
                entry.EndedAt is { } ended ? ended.ToUniversalTime() : DBNull.Value;
            command.Parameters.Add("message", NpgsqlDbType.Text).Value = Bound(entry.NativeMessageId);
            command.Parameters.Add("run", NpgsqlDbType.Uuid).Value = (object?)entry.RunId ?? DBNull.Value;
            command.Parameters.Add("outbox", NpgsqlDbType.Uuid).Value = (object?)entry.OutboxId ?? DBNull.Value;
            command.Parameters.AddWithValue("detail", JsonSerializer.Serialize(entry.Detail ?? new { }, DetailJson));
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        catch (Exception exception) when (exception is NpgsqlException or TimeoutException or InvalidOperationException
            && !cancellationToken.IsCancellationRequested)
        {
            // Diagnostics only: at most one warning a minute.
            var now = timeProvider.GetTimestamp();
            if (_lastWarningTimestamp != long.MinValue
                && timeProvider.GetElapsedTime(_lastWarningTimestamp, now) < TimeSpan.FromMinutes(1)) return;
            _lastWarningTimestamp = now;
            if (logger.IsEnabled(LogLevel.Warning))
                logger.LogWarning(exception, "A voice activity record ({Kind}) could not be stored", entry.Kind);
        }
    }

    /// <summary>
    /// Deletes rows older than the retention, a bounded batch from each owner in any account state
    /// (retention, spec 8.3). Returns the rows deleted.
    /// </summary>
    internal async Task<int> PruneAsync(CancellationToken cancellationToken)
    {
        var deleted = 0;
        foreach (var owner in await AccountDirectory.AllOwnersAsync(_connectionString, cancellationToken))
        {
            await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, owner, cancellationToken);
            await using var command = new NpgsqlCommand("""
                DELETE FROM channel_voice_activity
                WHERE id IN (SELECT id FROM channel_voice_activity
                             WHERE owner_user_id=@owner
                               AND created_at < clock_timestamp() - make_interval(days => @days)
                             ORDER BY created_at LIMIT @batch);
                """, ownerDb.Connection);
            command.Parameters.AddWithValue("owner", owner);
            command.Parameters.AddWithValue("days", RetentionDays);
            command.Parameters.AddWithValue("batch", PruneBatch);
            deleted += await command.ExecuteNonQueryAsync(cancellationToken);
        }
        return deleted;
    }

    // The owner of the room's enabled route, while they are an active Administrator (spec 10.3: a suspended or
    // ineligible owner's routes start nothing, diagnostics included).
    private async Task<Guid?> ReadRoomOwnerAsync(Guid account, string? scope, string conversation, CancellationToken cancellationToken)
    {
        await using var connection = await SystemDb.OpenAsync(_connectionString, cancellationToken);
        await using var command = new NpgsqlCommand("""
            SELECT route.owner_user_id FROM channel_routes route
            JOIN users owner_account ON owner_account.id=route.owner_user_id
            WHERE route.account_id=@account AND route.native_scope_id IS NOT DISTINCT FROM @scope
              AND route.native_conversation_id=@conversation AND route.native_thread_id IS NULL
              AND route.enabled AND owner_account.state='active' AND owner_account.role='Administrator';
            """, connection);
        command.Parameters.AddWithValue("account", account);
        command.Parameters.Add("scope", NpgsqlDbType.Text).Value = (object?)scope ?? DBNull.Value;
        command.Parameters.AddWithValue("conversation", conversation);
        return await command.ExecuteScalarAsync(cancellationToken) as Guid?;
    }

    private static object Bound(string? value) => value is null ? DBNull.Value : value.Length <= 500 ? value : value[..500];
}
