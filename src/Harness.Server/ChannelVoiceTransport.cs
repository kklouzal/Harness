using Npgsql;
using System.Text.Json;
using System.Threading.Channels;

internal sealed record CloakVoiceUtterance(
    string EventKey,
    string NativeMessageId,
    string ScopeId,
    string ConversationId,
    string NativeUserId,
    string? NativeUserDisplayName,
    string AudioPath,
    string MediaType,
    DateTime? OccurredAt)
{
    internal static CloakVoiceUtterance Parse(JsonElement value)
    {
        static string Required(JsonElement item, string name, int maximum = 500)
        {
            if (!item.TryGetProperty(name, out var property)
                || property.ValueKind != JsonValueKind.String
                || string.IsNullOrWhiteSpace(property.GetString())
                || property.GetString()!.Length > maximum)
                throw new ChannelProtocolException(
                    $"Cloak returned an invalid voice {name} field.");
            return property.GetString()!;
        }
        DateTime? occurredAt = null;
        if (value.TryGetProperty("occurredAt", out var occurred)
            && occurred.ValueKind != JsonValueKind.Null)
        {
            if (occurred.ValueKind != JsonValueKind.String
                || !DateTime.TryParse(occurred.GetString(), null,
                    System.Globalization.DateTimeStyles.RoundtripKind, out var parsed)
                || parsed.Kind == DateTimeKind.Unspecified)
                throw new ChannelProtocolException(
                    "Cloak returned an invalid voice occurredAt field.");
            occurredAt = parsed.ToUniversalTime();
        }
        var displayName = value.TryGetProperty("userDisplayName", out var display)
                          && display.ValueKind == JsonValueKind.String
                          && !string.IsNullOrWhiteSpace(display.GetString())
                          && display.GetString()!.Length <= 500
            ? display.GetString() : null;
        var mediaType = Required(value, "mediaType", 100);
        if (!mediaType.StartsWith("audio/", StringComparison.OrdinalIgnoreCase))
            throw new ChannelProtocolException(
                "Cloak returned a non-audio voice media type.");
        return new(Required(value, "eventKey"), Required(value, "messageId"),
            Required(value, "scopeId"), Required(value, "conversationId"),
            Required(value, "userId"), displayName,
            Required(value, "audioPath", 4_096), mediaType, occurredAt);
    }
}

internal sealed record ChannelVoiceIngressItem(
    ChannelAccountContext Account,
    CloakVoiceUtterance Utterance);

internal sealed class ChannelVoiceIngressQueue(CloakAdapterSettings settings)
{
    private const int Capacity = 32;
    private readonly Channel<ChannelVoiceIngressItem> _channel =
        Channel.CreateBounded<ChannelVoiceIngressItem>(new BoundedChannelOptions(Capacity)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = false
        });

    internal bool TryEnqueue(
        ChannelAccountContext account,
        CloakVoiceUtterance utterance)
    {
        if (_channel.Writer.TryWrite(new(account, utterance))) return true;
        DeleteIfOwned(account.Id, utterance.AudioPath);
        return false;
    }

    internal ValueTask<ChannelVoiceIngressItem> ReadAsync(
        CancellationToken cancellationToken) =>
        _channel.Reader.ReadAsync(cancellationToken);

    internal string ValidateOwnedPath(Guid accountId, string path)
    {
        var fullPath = ResolveOwnedPath(accountId, path);
        var info = new FileInfo(fullPath);
        if (!info.Exists || info.LinkTarget is not null || info.Length is <= 0
            or > ProviderSpeechContract.MaxAudioBytes)
            throw new ChannelProtocolException("Cloak voice audio file is invalid.");
        return fullPath;
    }

    internal void DeleteIfOwned(Guid accountId, string path)
    {
        // Cleanup intentionally checks ownership, not payload validity. A zero-length,
        // oversized, or symlink spool is invalid for admission but is still safe to
        // unlink when the directory itself proves that this account owns the entry.
        try { File.Delete(ResolveOwnedPath(accountId, path)); }
        catch (Exception exception) when (exception is IOException
                or UnauthorizedAccessException or ChannelProtocolException)
        { }
    }

    private string ResolveOwnedPath(Guid accountId, string path)
    {
        try
        {
            var root = Path.GetFullPath(Path.Combine(settings.MediaRootPath,
                accountId.ToString("N")));
            var fullPath = Path.GetFullPath(path);
            var comparison = OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (!string.Equals(Path.GetDirectoryName(fullPath), root, comparison))
                throw new ChannelProtocolException(
                    "Cloak voice audio is outside its account spool.");
            return fullPath;
        }
        catch (Exception exception) when (exception is ArgumentException
                or NotSupportedException or IOException)
        {
            throw new ChannelProtocolException(
                "Cloak voice audio path is invalid.", exception);
        }
    }
}

internal sealed class ChannelVoiceIngressWorker(
    IConfiguration configuration,
    ChannelVoiceIngressQueue queue,
    ProviderSpeechService speech,
    ChannelInboxStore inbox,
    DatabaseInitializationReadiness readiness,
    ILogger<ChannelVoiceIngressWorker> logger) : BackgroundService
{
    private readonly string _connectionString = configuration.GetConnectionString("Postgres")
        ?? throw new InvalidOperationException(
            "Required configuration 'ConnectionStrings:Postgres' is missing or empty.");

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await readiness.WaitAsync(stoppingToken);
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                var item = await queue.ReadAsync(stoppingToken);
                await ProcessAsync(item, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    private async Task ProcessAsync(
        ChannelVoiceIngressItem item,
        CancellationToken cancellationToken)
    {
        string? path = null;
        try
        {
            path = queue.ValidateOwnedPath(item.Account.Id, item.Utterance.AudioPath);
            if (!await IsAuthorizedAsync(item, cancellationToken))
            {
                logger.LogInformation(
                    "Ignored unauthorized Cloak voice speaker {NativeUserId} for account {AccountId}",
                    item.Utterance.NativeUserId, item.Account.Id);
                return;
            }
            await using var audio = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.Read, 81_920,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            var transcription = await speech.TranscribeAsync(item.Account.OwnerUserId,
                new(audio, item.Utterance.MediaType, FileName: Path.GetFileName(path)),
                cancellationToken);
            await inbox.ReceiveAsync(item.Account, new(
                item.Utterance.EventKey, "message", "group",
                new(item.Utterance.ScopeId, item.Utterance.ConversationId, null),
                item.Utterance.NativeUserId, item.Utterance.NativeUserDisplayName,
                item.Utterance.NativeMessageId, null, transcription.Text,
                item.Utterance.OccurredAt, "voice"), cancellationToken);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(exception,
                "Cloak voice utterance for account {AccountId} could not be admitted",
                item.Account.Id);
        }
        finally
        {
            queue.DeleteIfOwned(item.Account.Id, item.Utterance.AudioPath);
        }
    }

    private async Task<bool> IsAuthorizedAsync(
        ChannelVoiceIngressItem item,
        CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT 1
            FROM channel_accounts a
            INNER JOIN channel_bindings b
              ON b.account_id=a.id AND b.owner_user_id=a.owner_user_id
            INNER JOIN channel_allowed_users u
              ON u.binding_id=b.id AND u.owner_user_id=b.owner_user_id
            WHERE a.id=@account_id AND a.owner_user_id=@owner_user_id
              AND a.enabled AND a.authentication_state IN ('not_required','authenticated')
              AND b.enabled AND b.native_available AND b.channel_mode='voice'
              AND b.conversation_kind='group' AND b.routing_mode='single'
              AND b.native_scope_id=@scope_id
              AND b.native_conversation_id=@conversation_id
              AND b.native_thread_id IS NULL
              AND u.native_user_id=@user_id AND u.enabled
            LIMIT 1;
            """;
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("account_id", item.Account.Id);
        command.Parameters.AddWithValue("owner_user_id", item.Account.OwnerUserId);
        command.Parameters.AddWithValue("scope_id", item.Utterance.ScopeId);
        command.Parameters.AddWithValue("conversation_id", item.Utterance.ConversationId);
        command.Parameters.AddWithValue("user_id", item.Utterance.NativeUserId);
        return await command.ExecuteScalarAsync(cancellationToken) is not null;
    }
}

internal sealed record ChannelVoiceOutboxItem(
    Guid Id,
    Guid OwnerUserId,
    Guid AccountId,
    int AttemptNumber,
    ChannelVoiceTarget Target,
    string Content,
    bool BindingActive);

internal sealed class ChannelVoiceOutboxStore(IConfiguration configuration)
{
    private readonly string _connectionString = configuration.GetConnectionString("Postgres")
        ?? throw new InvalidOperationException(
            "Required configuration 'ConnectionStrings:Postgres' is missing or empty.");

    internal async Task ProjectTerminalRunsAsync(CancellationToken cancellationToken)
    {
        const string sql = """
            INSERT INTO channel_voice_outbox (
                id, owner_user_id, account_id, binding_id, source_event_id,
                source_run_id,
                native_scope_id, native_conversation_id, content, created_at)
            SELECT gen_random_uuid(), e.owner_user_id, e.account_id, e.binding_id, e.id,
                   r.id,
                   e.native_scope_id, e.native_conversation_id,
                   CASE WHEN r.status='succeeded' THEN terminal.content
                        ELSE 'Harness could not complete that request.' END,
                   r.created_at
            FROM runs r
            INNER JOIN channel_inbound_events e
              ON e.id=r.channel_origin_event_id
             AND e.owner_user_id=r.owner_user_id
            LEFT JOIN LATERAL (
                SELECT content FROM messages
                WHERE run_id=r.id AND owner_user_id=r.owner_user_id AND role='assistant'
                ORDER BY run_sequence DESC, created_at DESC, id DESC LIMIT 1
            ) terminal ON TRUE
            WHERE e.status='admitted' AND e.kind='message' AND e.channel_mode='voice'
              AND r.status IN ('succeeded','failed')
              AND (r.status <> 'succeeded' OR terminal.content IS NOT NULL)
            ON CONFLICT DO NOTHING;
            """;
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    internal async Task<ChannelVoiceOutboxItem?> ClaimAsync(
        CancellationToken cancellationToken)
    {
        const string sql = """
            WITH recovered AS (
                UPDATE channel_voice_outbox
                SET status='indeterminate', lease_until=NULL,
                    last_error='Harness restarted while voice playback was in progress; playback completion is unknown.',
                    updated_at=clock_timestamp()
                WHERE status='playing' AND lease_until < clock_timestamp()
            ), candidate AS (
                SELECT o.id,
                       a.type='cloak'
                         AND a.enabled AND b.enabled AND b.native_available
                         AND b.channel_mode='voice'
                         AND b.conversation_kind='group'
                         AND b.routing_mode='single'
                         AND b.native_scope_id=o.native_scope_id
                         AND b.native_conversation_id=o.native_conversation_id
                         AND b.native_thread_id IS NULL
                         AND a.authentication_state IN ('not_required','authenticated')
                         AS binding_active
                FROM channel_voice_outbox o
                INNER JOIN channel_accounts a
                  ON a.id=o.account_id AND a.owner_user_id=o.owner_user_id
                INNER JOIN channel_bindings b
                  ON b.id=o.binding_id AND b.owner_user_id=o.owner_user_id
                WHERE o.status='queued'
                ORDER BY o.created_at, o.source_run_id NULLS FIRST, o.id
                FOR UPDATE OF o SKIP LOCKED LIMIT 1
            )
            UPDATE channel_voice_outbox o
            SET status='playing', attempt_count=attempt_count+1,
                lease_until=clock_timestamp()+interval '30 minutes',
                updated_at=clock_timestamp()
            FROM candidate WHERE o.id=candidate.id
            RETURNING o.id, o.owner_user_id, o.account_id, o.attempt_count,
                      o.native_scope_id, o.native_conversation_id, o.content,
                      candidate.binding_active;
            """;
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        return new(reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(2),
            reader.GetInt32(3), new(reader.GetString(4), reader.GetString(5)),
            reader.GetString(6), reader.GetBoolean(7));
    }

    internal async Task CompleteAsync(
        ChannelVoiceOutboxItem item,
        string status,
        string? error,
        CancellationToken cancellationToken)
    {
        if (status is not ("played" or "skipped" or "indeterminate"))
            throw new ArgumentOutOfRangeException(nameof(status));
        const string sql = """
            UPDATE channel_voice_outbox
            SET status=@status, lease_until=NULL, last_error=@error,
                completed_at=clock_timestamp(), updated_at=clock_timestamp()
            WHERE id=@id AND status='playing' AND attempt_count=@attempt;
            """;
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("id", item.Id);
        command.Parameters.AddWithValue("attempt", item.AttemptNumber);
        command.Parameters.AddWithValue("status", status);
        ChannelInboxStore.AddNullableText(command, "error", error is null
            ? null : ChannelInboxStore.Bound(error, 1_000));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}

internal sealed class ChannelVoiceOutboxWorker(
    ChannelVoiceOutboxStore store,
    CloakRuntimeHost cloak,
    ProviderSpeechService speech,
    CloakAdapterSettings settings,
    DatabaseInitializationReadiness readiness,
    ILogger<ChannelVoiceOutboxWorker> logger) : BackgroundService
{
    internal const int MaxSpokenResponseCharacters = 4_000;
    private const string TruncationNotice =
        "\n\nThe response was shortened for voice. The full response is available in the Harness transcript.";

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await readiness.WaitAsync(stoppingToken);
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                ChannelVoiceOutboxItem? item = null;
                try
                {
                    await store.ProjectTerminalRunsAsync(stoppingToken);
                    item = await store.ClaimAsync(stoppingToken);
                    if (item is null)
                    {
                        await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken);
                        continue;
                    }
                    await DeliverAsync(item, stoppingToken);
                }
                catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
                {
                    logger.LogWarning(exception, "Voice delivery {DeliveryId} failed",
                        item?.Id);
                    if (item is not null)
                    {
                        try
                        {
                            await store.CompleteAsync(item, "indeterminate",
                                exception.Message, stoppingToken);
                        }
                        catch (Exception persistenceException)
                        {
                            logger.LogWarning(persistenceException,
                                "Voice delivery {DeliveryId} outcome could not be persisted",
                                item.Id);
                        }
                    }
                    else await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    private async Task DeliverAsync(
        ChannelVoiceOutboxItem item,
        CancellationToken cancellationToken)
    {
        if (!item.BindingActive)
        {
            await store.CompleteAsync(item, "skipped",
                "The source voice binding or account is no longer active.",
                cancellationToken);
            return;
        }
        var session = await cloak.ReadVoiceSessionAsync(item.AccountId, cancellationToken);
        if (session.Status != "connected" || !session.CanSpeak
            || session.ScopeId != item.Target.ScopeId
            || session.ConversationId != item.Target.ConversationId)
        {
            await store.CompleteAsync(item, "skipped",
                "The bot was not media-ready in the source voice channel when the response completed.",
                cancellationToken);
            return;
        }

        foreach (var chunk in SpeechChunks(SpokenContent(item.Content)))
        {
            var directory = Path.Combine(settings.MediaRootPath,
                item.AccountId.ToString("N"));
            Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, $"{Guid.NewGuid():N}.audio");
            var transferred = false;
            try
            {
                await using (var destination = new FileStream(path, FileMode.CreateNew,
                    FileAccess.Write, FileShare.None, 81_920,
                    FileOptions.Asynchronous | FileOptions.SequentialScan))
                    await speech.SynthesizeAsync(item.OwnerUserId,
                        new(chunk), destination, cancellationToken);
                transferred = true;
                await cloak.PlayOwnedAudioAsync(item.AccountId, item.Target, path, cancellationToken);
            }
            finally
            {
                try { if (!transferred) File.Delete(path); }
                catch (Exception exception) when (
                    exception is IOException or UnauthorizedAccessException)
                {
                    logger.LogWarning(exception,
                        "Could not remove temporary voice audio {AudioPath}", path);
                }
            }
        }
        await store.CompleteAsync(item, "played", null, cancellationToken);
    }

    internal static IReadOnlyList<string> SpeechChunks(string content)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(content);
        var result = new List<string>();
        for (var start = 0; start < content.Length;)
        {
            var length = Math.Min(ProviderSpeechContract.MaxTextCharacters,
                content.Length - start);
            if (start + length < content.Length)
            {
                var candidate = content.LastIndexOfAny(['.', '!', '?', '\n', ' '],
                    start + length - 1, length);
                if (candidate >= start + length / 2) length = candidate - start + 1;
                if (char.IsHighSurrogate(content[start + length - 1])
                    && char.IsLowSurrogate(content[start + length])) length--;
            }
            var chunk = content.Substring(start, length).Trim();
            if (chunk.Length > 0) result.Add(chunk);
            start += length;
        }
        return result;
    }

    internal static string SpokenContent(string content)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(content);
        if (content.Length <= MaxSpokenResponseCharacters) return content;
        var prefixLength = MaxSpokenResponseCharacters - TruncationNotice.Length;
        if (char.IsHighSurrogate(content[prefixLength - 1])
            && char.IsLowSurrogate(content[prefixLength])) prefixLength--;
        return content[..prefixLength].TrimEnd() + TruncationNotice;
    }
}
