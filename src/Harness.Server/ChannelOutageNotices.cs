using System.Globalization;
using System.Text;
using System.Text.Json;
using Npgsql;

// Where an outage notice goes: the native address a channel run came from. A voice turn's address is its voice channel,
// whose text chat shows the notice.
internal sealed record ChannelOutageNoticeTarget(
    string ConversationKind,
    ChannelNativeAddress Address,
    string? NativeTargetUserId,
    string? NativeGroupId);

internal sealed record ChannelOutageNoticePost(string NativeMessageId, DateTime SentAt);

// One plain bot message saying a run waits for its provider (docs/channels.md#provider-outages). Not a delivery: it is
// never a transcript message or an outbox row, mentions nobody, and the adapter deletes only its own message.
internal interface IChannelOutageNoticeCapability
{
    /// <summary>Posts the notice. Throws <see cref="ChannelOutageNoticeNotRecoverableException"/> when it can never be posted there.</summary>
    Task<ChannelOutageNoticePost> PostOutageNoticeAsync(ChannelAccountContext account, ChannelOutageNoticeTarget target, string content,
        CancellationToken cancellationToken);

    /// <summary>
    /// Deletes the notice; one already gone counts as deleted. Throws <see cref="ChannelOutageNoticeNotRecoverableException"/>
    /// when it can never be deleted (not this bot's message, or refused), any other exception when a retry may succeed.
    /// </summary>
    Task DeleteOutageNoticeAsync(ChannelAccountContext account, ChannelOutageNoticeTarget target, string nativeMessageId, DateTime? sentAt,
        CancellationToken cancellationToken);
}

internal sealed class ChannelOutageNoticeNotRecoverableException(string message) : Exception(message);

// Told by RunProviderPauses when a pause it knew about ended without a provider transition (cancel, Stop, deletion).
internal interface IProviderPauseEndListener
{
    void PauseEnded();
}

/// <summary>
/// What runs.provider_wait_notice holds once a notice is posted: enough to delete it after a resume, an end or a restart.
/// No message text.
/// </summary>
internal sealed record ChannelOutageNoticeRecord(
    int V,
    Guid AccountId,
    string MessageId,
    DateTime SentAt,
    string ConversationKind,
    string? ScopeId,
    string ConversationId,
    string? ThreadId,
    string? TargetUserId,
    string? GroupId)
{
    internal const int MaximumBytes = 4096;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    internal ChannelOutageNoticeTarget Target => new(ConversationKind, new(ScopeId, ConversationId, ThreadId), TargetUserId, GroupId);

    internal static ChannelOutageNoticeRecord From(Guid accountId, ChannelOutageNoticeTarget target, ChannelOutageNoticePost post) =>
        new(1, accountId, post.NativeMessageId, post.SentAt.ToUniversalTime(), target.ConversationKind, target.Address.ScopeId,
            target.Address.ConversationId, target.Address.ThreadId, target.NativeTargetUserId, target.NativeGroupId);

    internal string Serialize() => JsonSerializer.Serialize(this, Json);

    internal static ChannelOutageNoticeRecord Parse(string json)
    {
        var record = JsonSerializer.Deserialize<ChannelOutageNoticeRecord>(json, Json);
        if (record is null || record.V != 1 || record.AccountId == Guid.Empty || string.IsNullOrEmpty(record.MessageId)
            || record.ConversationKind is not ("direct" or "group") || string.IsNullOrEmpty(record.ConversationId))
            throw new JsonException("The recorded outage notice is invalid.");
        return record with { SentAt = DateTime.SpecifyKind(record.SentAt.ToUniversalTime(), DateTimeKind.Utc) };
    }

    // Whether a notice to this target fits the column with the longest message id an adapter may report.
    internal static bool Fits(Guid accountId, ChannelOutageNoticeTarget target) =>
        Encoding.UTF8.GetByteCount(From(accountId, target, new(new string('0', 500), DateTime.UnixEpoch)).Serialize()) <= MaximumBytes;
}

/// <summary>
/// Cloak notices for runs paused on a provider outage (docs/channels.md#provider-outages). A paused run that a channel
/// message started gets one bot message where it came from, posted once with absolute times (no edits), recorded in
/// runs.provider_wait_notice, and deleted when the run resumes or ends; the record is cleared only after the delete, so a
/// restart in between still deletes it. Reconciles from durable state, idempotently: on every outage transition, when a
/// pause ends, at startup and every minute. A failed post or delete is retried with backoff and never touches the run.
/// </summary>
internal sealed class ChannelOutageNotices : BackgroundService, IProviderOutageListener, IProviderPauseEndListener
{
    internal static readonly TimeSpan ReconcileInterval = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan FirstRetryDelay = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan MaximumRetryDelay = TimeSpan.FromMinutes(10);
    // A notice whose run row is gone (its conversation deleted between the run's end and the delete) is deleted from
    // memory; this many failures give it up.
    private const int MaximumOrphanAttempts = 8;
    private const int MaximumProviderNameLength = 100;
    private readonly string _connectionString;
    private readonly ChannelAdapterCatalog _adapters;
    private readonly DatabaseInitializationReadiness _readiness;
    private readonly TimeProvider _clock;
    private readonly ILogger<ChannelOutageNotices> _logger;
    private readonly WakeSignal _wake = new();
    private readonly SemaphoreSlim _pass = new(1, 1);
    // Per run: failures since the last success and when the next attempt is due (a TimeProvider timestamp and delay).
    private readonly Dictionary<Guid, Retry> _retries = [];
    // Posted notices: recorded on their runs, as last seen, so one whose run row disappears is still deleted; or not yet
    // recorded, because storage failed after the post, so the next pass records or deletes it instead of posting another.
    private readonly Dictionary<Guid, Known> _known = [];

    public ChannelOutageNotices(IConfiguration configuration, ChannelAdapterCatalog adapters, RunProviderPauses pauses,
        DatabaseInitializationReadiness readiness, TimeProvider clock, ILogger<ChannelOutageNotices> logger)
    {
        _connectionString = ConfigurationValue.Required(configuration.GetConnectionString("Postgres"), "ConnectionStrings:Postgres");
        _adapters = adapters;
        _readiness = readiness;
        _clock = clock;
        _logger = logger;
        pauses.AddNoticeListener(this);
    }

    // The runs side has acted on each transition (paused, resumed, ended) before these arrive.
    public Task OutageChangedAsync(ProviderOutageSnapshot outage, CancellationToken cancellationToken) => Signal();

    public Task ProviderRecoveredAsync(Guid providerId, ProviderConfig live, CancellationToken cancellationToken) => Signal();

    public Task ProviderGoneAsync(Guid providerId, string reason, CancellationToken cancellationToken) => Signal();

    public void PauseEnded() => _wake.Signal();

    private Task Signal()
    {
        _wake.Signal();
        return Task.CompletedTask;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await _readiness.WaitAsync(stoppingToken);
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try { await ReconcileAsync(stoppingToken); }
                catch (Exception exception) when (exception is NpgsqlException or TimeoutException)
                {
                    if (_logger.IsEnabled(LogLevel.Warning))
                        _logger.LogWarning(exception, "Provider outage notices could not be reconciled; retrying");
                }
                await _wake.WaitAsync(NextPass(), _clock, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    // The next pass: the periodic one, or sooner when a retry falls due.
    private TimeSpan NextPass()
    {
        var next = ReconcileInterval;
        lock (_retries)
            foreach (var retry in _retries.Values)
            {
                var due = retry.Delay - _clock.GetElapsedTime(retry.FailedAt);
                if (due < next) next = due;
            }
        return next < TimeSpan.FromSeconds(1) ? TimeSpan.FromSeconds(1) : next;
    }

    /// <summary>One pass: posts missing notices of paused channel runs and deletes those whose run is no longer paused.</summary>
    internal async Task ReconcileAsync(CancellationToken cancellationToken)
    {
        await _pass.WaitAsync(cancellationToken);
        try
        {
            var seen = new HashSet<Guid>();
            foreach (var owner in await AccountDirectory.ReadAsync(_connectionString,
                         "SELECT id FROM harness_owners_with_provider_wait_notices() AS id ORDER BY id", cancellationToken))
                foreach (var row in await ReadAsync(owner, cancellationToken))
                {
                    seen.Add(row.RunId);
                    await ApplyAsync(owner, row, cancellationToken);
                }
            // A recorded notice whose run row is gone: deleted from what was last seen.
            foreach (var (runId, known) in _known.Where(item => !seen.Contains(item.Key)).ToArray())
            {
                if (!Due(runId)) continue;
                var outcome = await DeleteAsync(runId, known.Account, known.Record, cancellationToken);
                if (outcome != DeleteOutcome.Failed || Failures(runId) >= MaximumOrphanAttempts)
                {
                    _known.Remove(runId);
                    lock (_retries) _retries.Remove(runId);
                }
            }
            lock (_retries)
                foreach (var stale in _retries.Keys.Where(id => !seen.Contains(id) && !_known.ContainsKey(id)).ToArray())
                    _retries.Remove(stale);
        }
        finally
        {
            _pass.Release();
        }
    }

    private async Task ApplyAsync(Guid owner, Row row, CancellationToken cancellationToken)
    {
        if (row.Notice is { } notice)
        {
            if (row.Account is { } account) _known[row.RunId] = new(account, notice);
            if (row.Paused) return;
            // The account is gone: nothing can delete the message any more.
            if (row.Account is null)
            {
                await ClearAsync(owner, row.RunId, notice, cancellationToken);
                return;
            }
            if (!row.AccountAvailable || !Due(row.RunId)) return;
            if (await DeleteAsync(row.RunId, row.Account, notice, cancellationToken) != DeleteOutcome.Failed)
                await ClearAsync(owner, row.RunId, notice, cancellationToken);
            return;
        }
        if (_known.TryGetValue(row.RunId, out var unrecorded) && !unrecorded.Recorded)
        {
            if (await RecordAsync(owner, row.RunId, unrecorded.Record, cancellationToken))
                _known[row.RunId] = unrecorded with { Recorded = true };
            return;
        }
        if (!row.Paused || row.Account is not { } origin || row.Target is not { } target || !row.AccountAvailable
            || !_adapters.TryResolveCapability<IChannelOutageNoticeCapability>(origin.Type, out var capability)
            || !Due(row.RunId))
            return;
        if (!ChannelOutageNoticeRecord.Fits(origin.Id, target))
        {
            if (_logger.IsEnabled(LogLevel.Warning))
                _logger.LogWarning("Run {RunId}'s channel address is too long to record an outage notice; none is posted", row.RunId);
            return;
        }
        ChannelOutageNoticeRecord posted;
        try
        {
            var post = await capability!.PostOutageNoticeAsync(origin, target,
                Content(row.ProviderName, row.Since, _clock.GetUtcNow().UtcDateTime), cancellationToken);
            posted = ChannelOutageNoticeRecord.From(origin.Id, target, post);
            Succeeded(row.RunId);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            Failed(row.RunId, exception, "posted", exception is ChannelOutageNoticeNotRecoverableException ? MaximumRetryDelay : null);
            return;
        }
        if (_logger.IsEnabled(LogLevel.Information))
            _logger.LogInformation("Posted an outage notice for paused run {RunId} on channel account {AccountId}", row.RunId, origin.Id);
        // Known before it is recorded, which may fail. When the run row went away between the read and the post (its
        // conversation was deleted), the notice is taken down again from here. A stopping server still records it, for a
        // bounded time: only the record lets the next process remove it.
        _known[row.RunId] = new(origin, posted, Recorded: false);
        using var recording = new CancellationTokenSource();
        using var bounded = cancellationToken.Register(() => recording.CancelAfter(TimeSpan.FromSeconds(5)));
        if (await RecordAsync(owner, row.RunId, posted, recording.Token))
            _known[row.RunId] = new(origin, posted);
    }

    private enum DeleteOutcome { Deleted, Unrecoverable, Failed }

    private async Task<DeleteOutcome> DeleteAsync(Guid runId, ChannelAccountContext account, ChannelOutageNoticeRecord notice,
        CancellationToken cancellationToken)
    {
        if (!_adapters.TryResolveCapability<IChannelOutageNoticeCapability>(account.Type, out var capability))
            return DeleteOutcome.Unrecoverable;
        try
        {
            await capability!.DeleteOutageNoticeAsync(account, notice.Target, notice.MessageId, notice.SentAt, cancellationToken);
            Succeeded(runId);
            if (_logger.IsEnabled(LogLevel.Information))
                _logger.LogInformation("Removed the outage notice of run {RunId} on channel account {AccountId}", runId, account.Id);
            return DeleteOutcome.Deleted;
        }
        catch (ChannelOutageNoticeNotRecoverableException exception)
        {
            Succeeded(runId);
            if (_logger.IsEnabled(LogLevel.Warning))
                _logger.LogWarning(exception, "The outage notice of run {RunId} can never be removed; its record is cleared", runId);
            return DeleteOutcome.Unrecoverable;
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            Failed(runId, exception, "removed", null);
            return DeleteOutcome.Failed;
        }
    }

    private async Task<List<Row>> ReadAsync(Guid owner, CancellationToken cancellationToken)
    {
        // A notice is addressed by its record (its origin event may be gone); a run without one by its origin event.
        const string sql = """
            SELECT r.id, r.provider_name, r.provider_wait_since,
                   r.status='running' AND r.provider_wait_since IS NOT NULL AND r.provider_wait_resume_at IS NULL,
                   r.provider_wait_notice::text,
                   e.conversation_kind, e.native_scope_id, e.native_conversation_id, e.native_thread_id, e.native_user_id,
                   e.native_group_id,
                   a.id, a.state_namespace, a.type, a.configuration::text,
                   COALESCE(a.enabled AND a.authentication_state IN ('not_required','authenticated'), FALSE)
            FROM runs r
            LEFT JOIN channel_inbound_events e
              ON r.provider_wait_notice IS NULL AND e.id=r.channel_origin_event_id AND e.owner_user_id=r.owner_user_id
            LEFT JOIN channel_accounts a ON a.id = CASE WHEN r.provider_wait_notice IS NULL THEN e.account_id
                                                        ELSE (r.provider_wait_notice->>'accountId')::uuid END
            WHERE r.owner_user_id=@owner
              AND (r.provider_wait_notice IS NOT NULL
                   OR (r.provider_wait_since IS NOT NULL AND r.provider_wait_resume_at IS NULL
                       AND r.channel_origin_event_id IS NOT NULL))
            ORDER BY r.created_at, r.id;
            """;
        var rows = new List<Row>();
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, owner, cancellationToken);
        await using var command = new NpgsqlCommand(sql, ownerDb.Connection);
        command.Parameters.AddWithValue("owner", owner);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            ChannelOutageNoticeTarget? target = reader.IsDBNull(5) ? null : new(reader.GetString(5),
                new(reader.IsDBNull(6) ? null : reader.GetString(6), reader.GetString(7), reader.IsDBNull(8) ? null : reader.GetString(8)),
                reader.GetString(5) == "direct" ? reader.GetString(9) : null, reader.IsDBNull(10) ? null : reader.GetString(10));
            ChannelAccountContext? account = reader.IsDBNull(11) ? null : new(reader.GetGuid(11), reader.GetGuid(12), reader.GetString(13),
                ChannelConfiguration.Parse(reader.GetString(14)));
            rows.Add(new(reader.GetGuid(0), reader.GetString(1), reader.IsDBNull(2) ? DateTime.MinValue : reader.GetDateTime(2),
                reader.GetBoolean(3), reader.IsDBNull(4) ? null : ChannelOutageNoticeRecord.Parse(reader.GetString(4)),
                target, account, reader.GetBoolean(15)));
        }
        return rows;
    }

    // Records a posted notice; false when the run row is gone. A run that ended meanwhile keeps the record, and the next
    // pass deletes it.
    private async Task<bool> RecordAsync(Guid owner, Guid runId, ChannelOutageNoticeRecord notice, CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, owner, cancellationToken);
        await using var command = new NpgsqlCommand("""
            UPDATE runs SET provider_wait_notice=@notice::jsonb
            WHERE id=@id AND owner_user_id=@owner AND provider_wait_notice IS NULL;
            """, ownerDb.Connection);
        command.Parameters.AddWithValue("id", runId);
        command.Parameters.AddWithValue("owner", owner);
        command.Parameters.AddWithValue("notice", notice.Serialize());
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    private async Task ClearAsync(Guid owner, Guid runId, ChannelOutageNoticeRecord notice, CancellationToken cancellationToken)
    {
        await using (var ownerDb = await OwnerDb.ScopeAsync(_connectionString, owner, cancellationToken))
        await using (var command = new NpgsqlCommand("""
            UPDATE runs SET provider_wait_notice=NULL
            WHERE id=@id AND owner_user_id=@owner AND provider_wait_notice->>'messageId'=@message;
            """, ownerDb.Connection))
        {
            command.Parameters.AddWithValue("id", runId);
            command.Parameters.AddWithValue("owner", owner);
            command.Parameters.AddWithValue("message", notice.MessageId);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        _known.Remove(runId);
        lock (_retries) _retries.Remove(runId);
    }

    /// <summary>The notice: the provider, since when (absolute, so it never needs an edit), and that the reply continues by itself.</summary>
    internal static string Content(string providerName, DateTime since, DateTime now)
    {
        var name = new string([.. providerName.Select(character => char.IsControl(character) ? ' ' : character)]).Trim();
        if (name.Length == 0) name = "The model provider";
        else if (name.Length > MaximumProviderNameLength) name = TextBounds.Truncate(name, MaximumProviderNameLength - 1) + "…";
        var sinceUtc = since.ToUniversalTime();
        var at = sinceUtc.ToString(sinceUtc.Date == now.ToUniversalTime().Date ? "HH:mm" : "d MMM HH:mm", CultureInfo.InvariantCulture);
        return $"{name} is not responding (since {at} UTC). Harness tries again every "
            + $"{(int)ProviderOutageSchedule.Steady.TotalSeconds} seconds; the reply continues automatically when it is back.";
    }

    private bool Due(Guid runId)
    {
        lock (_retries)
            return !_retries.TryGetValue(runId, out var retry) || _clock.GetElapsedTime(retry.FailedAt) >= retry.Delay;
    }

    private int Failures(Guid runId)
    {
        lock (_retries) return _retries.TryGetValue(runId, out var retry) ? retry.Failures : 0;
    }

    private void Succeeded(Guid runId)
    {
        lock (_retries) _retries.Remove(runId);
    }

    private void Failed(Guid runId, Exception exception, string action, TimeSpan? delay)
    {
        int failures;
        lock (_retries)
        {
            failures = (_retries.TryGetValue(runId, out var previous) ? previous.Failures : 0) + 1;
            var backoff = delay ?? TimeSpan.FromTicks(Math.Min(MaximumRetryDelay.Ticks,
                FirstRetryDelay.Ticks << Math.Min(failures - 1, 10)));
            _retries[runId] = new(failures, _clock.GetTimestamp(), backoff);
        }
        // Presentation only: the run is never affected.
        if (_logger.IsEnabled(LogLevel.Warning))
            _logger.LogWarning(exception, "The outage notice of run {RunId} could not be {Action} (attempt {Attempt}); retrying later",
                runId, action, failures);
    }

    public override void Dispose()
    {
        _wake.Dispose();
        _pass.Dispose();
        base.Dispose();
    }

    private sealed record Row(Guid RunId, string ProviderName, DateTime Since, bool Paused, ChannelOutageNoticeRecord? Notice,
        ChannelOutageNoticeTarget? Target, ChannelAccountContext? Account, bool AccountAvailable);

    private sealed record Known(ChannelAccountContext Account, ChannelOutageNoticeRecord Record, bool Recorded = true);

    private sealed record Retry(int Failures, long FailedAt, TimeSpan Delay);

    private sealed class WakeSignal : CoalescingWakeSignal;
}
