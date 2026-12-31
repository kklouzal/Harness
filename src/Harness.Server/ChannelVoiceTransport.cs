using Npgsql;
using NpgsqlTypes;
using System.Text;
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
    DateTime? OccurredAt,
    Guid SessionId = default,
    DateTime? StartedAt = null,
    DateTime? EndedAt = null,
    string? NativeUserName = null,
    JsonElement? Turn = null,
    Guid? UnstartedDeliveryId = null)
{
    // What the voice models saw. Diagnostics must never fail an utterance, so malformed or oversized
    // data is left out. Admission takes only the bounded overlap and detected speech measurements.
    private const int MaximumTurnCharacters = 2_048;
    private static JsonElement? ReadTurn(JsonElement value) =>
        value.TryGetProperty("turn", out var turn) && turn.ValueKind == JsonValueKind.Object
            && turn.GetRawText().Length <= MaximumTurnCharacters ? turn.Clone() : null;

    internal bool? OthersSpeaking => Turn is { ValueKind: JsonValueKind.Object } turn
        && turn.TryGetProperty("othersSpeaking", out var overlap)
            ? overlap.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                _ => null,
            }
            : null;

    // speechMs counts the samples that the segmenter classified as speech. Receiver timing spans
    // the complete utterance and therefore includes pauses and silence.
    internal int? SpeechMilliseconds => Turn is { ValueKind: JsonValueKind.Object } turn
        && turn.TryGetProperty("speechMs", out var speech)
        && speech.ValueKind == JsonValueKind.Number && speech.TryGetInt32(out var milliseconds)
        && milliseconds is >= 0 and <= ChannelInboundContract.MaximumVoiceSpeechMilliseconds ? milliseconds : null;

    internal static CloakVoiceUtterance Parse(JsonElement value)
    {
        static string Required(JsonElement item, string name, int maximum = 500)
        {
            if (!item.TryGetProperty(name, out var property)
                || property.ValueKind != JsonValueKind.String
                || string.IsNullOrWhiteSpace(property.GetString())
                || property.GetString()!.Length > maximum
                || !TextBounds.IsPersistable(property.GetString()!))
                throw new ChannelProtocolException(
                    $"Cloak returned an invalid voice {name} field.");
            return property.GetString()!;
        }
        DateTime? occurredAt = null;
        if (value.TryGetProperty("occurredAt", out var occurred)
            && occurred.ValueKind != JsonValueKind.Null)
        {
            if (occurred.ValueKind != JsonValueKind.String
                || !ChannelTimestamps.TryParseUtc(occurred.GetString(), out var parsed))
                throw new ChannelProtocolException(
                    "Cloak returned an invalid voice occurredAt field.");
            occurredAt = parsed;
        }
        string? OptionalName(string name)
        {
            if (!value.TryGetProperty(name, out var property) || property.ValueKind == JsonValueKind.Null) return null;
            string? text = null;
            if (property.ValueKind == JsonValueKind.String)
            {
                try { text = property.GetString(); }
                catch (InvalidOperationException) { text = null; }
            }
            if (string.IsNullOrWhiteSpace(text) || text.Length > 500 || !TextBounds.IsPersistable(text))
                throw new ChannelProtocolException($"Cloak returned an invalid voice {name} field.");
            return text;
        }
        var displayName = OptionalName("userDisplayName");
        var userName = OptionalName("userName");
        var mediaType = Required(value, "mediaType", 100);
        if (!mediaType.StartsWith("audio/", StringComparison.OrdinalIgnoreCase))
            throw new ChannelProtocolException(
                "Cloak returned a non-audio voice media type.");
        Guid sessionId = default;
        if (value.TryGetProperty("sessionId", out var sessionValue)
            && (sessionValue.ValueKind != JsonValueKind.String || !Guid.TryParse(sessionValue.GetString(), out sessionId)
                || sessionId == Guid.Empty))
            throw new ChannelProtocolException("Cloak returned an invalid voice sessionId field.");
        DateTime? ReadTime(string name)
        {
            if (!value.TryGetProperty(name, out var property)) return null;
            if (property.ValueKind != JsonValueKind.String || !ChannelTimestamps.TryParseUtc(property.GetString(), out var parsed))
                throw new ChannelProtocolException($"Cloak returned an invalid voice {name} field.");
            return parsed;
        }
        var startedAt = ReadTime("startedAt");
        var endedAt = ReadTime("endedAt");
        if (startedAt.HasValue != endedAt.HasValue || startedAt > endedAt)
            throw new ChannelProtocolException("Cloak returned invalid voice timing bounds.");
        if (sessionId != Guid.Empty && (startedAt is null || endedAt != occurredAt
                || !value.TryGetProperty("timingSource", out var timingSource)
                || timingSource.ValueKind != JsonValueKind.String || timingSource.GetString() != "receiver"))
            throw new ChannelProtocolException("Cloak returned invalid receiver voice timing metadata.");
        Guid? unstartedDelivery = null;
        if (value.TryGetProperty("unstartedDeliveryId", out var pending))
        {
            if (sessionId == Guid.Empty || pending.ValueKind != JsonValueKind.String || !pending.TryGetGuid(out var id) || id == Guid.Empty)
                throw new ChannelProtocolException("Cloak returned invalid first playback evidence.");
            unstartedDelivery = id;
        }
        return new(Required(value, "eventKey"), Required(value, "messageId"),
            Required(value, "scopeId"), Required(value, "conversationId"),
            Required(value, "userId"), displayName,
            Required(value, "audioPath", 4_096), mediaType, occurredAt, sessionId, startedAt, endedAt, userName,
            ReadTurn(value), unstartedDelivery);
    }
}

internal sealed record ChannelVoiceIngressItem(
    ChannelAccountContext Account,
    CloakVoiceUtterance Utterance,
    CloakSpoolOwnership.Lease Spool,
    ChannelVoiceContextToken? Context = null);

internal sealed class ChannelVoiceIngressQueue(CloakAdapterSettings settings, CloakSpoolOwnership spools)
{
    private readonly object _cleanupGate = new();
    private readonly Dictionary<string, CloakSpoolOwnership.Lease> _failedCleanup = new(StringComparer.Ordinal);
    private readonly Queue<ChannelVoiceIngressItem> _retained = new();
    private const int Capacity = 32;
    private readonly Channel<ChannelVoiceIngressItem> _channel =
        Channel.CreateBounded<ChannelVoiceIngressItem>(new BoundedChannelOptions(Capacity)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = false,
            SingleWriter = false
        });

    internal bool TryEnqueue(
        ChannelAccountContext account,
        CloakVoiceUtterance utterance,
        ChannelVoiceContextToken? context = null)
    {
        // Reserve before the Node reader hands ownership to any queued consumer.
        CloakSpoolOwnership.Lease lease;
        try { lease = spools.Reserve(account.Id, utterance.AudioPath, ".wav", "D"); }
        catch (ChannelAuthenticationUnavailableException)
        {
            // This native WAV is complete but never admitted. Confirm exact
            // unowned unlink before reporting an ordinary bounded rejection.
            spools.DeleteUnowned(account.Id, utterance.AudioPath, ".wav", "D");
            return false;
        }
        return TryEnqueueOwned(new(account, utterance, lease, context));
    }

    internal bool TryEnqueueOwned(ChannelVoiceIngressItem item)
    {
        lock (_cleanupGate)
            if (!item.Spool.Token.IsCancellationRequested && _channel.Writer.TryWrite(item)) return true;
        Finish(item.Spool);
        return false;
    }

    internal async ValueTask<ChannelVoiceIngressItem> ReadAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_cleanupGate)
            {
                if (_retained.TryDequeue(out var retained)) return retained;
                if (_channel.Reader.TryRead(out var item)) return item;
            }
            if (!await _channel.Reader.WaitToReadAsync(cancellationToken))
            {
                lock (_cleanupGate)
                    if (_retained.TryDequeue(out var retained)) return retained;
                throw new ChannelClosedException();
            }
        }
    }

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
        var owned = ResolveOwnedPath(accountId, path);
        try { spools.DeleteUnowned(accountId, owned, ".wav", "D"); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _channel.Writer.TryComplete();
            throw new ChannelProtocolException("Cloak owned voice spool cleanup failed; its path remains retained.", exception);
        }
    }

    internal void Finish(CloakSpoolOwnership.Lease lease)
    {
        try { lease.Finish(); }
        catch
        {
            lock (_cleanupGate)
            {
                _channel.Writer.TryComplete();
                _failedCleanup[lease.Path] = lease;
            }
            throw;
        }
        lock (_cleanupGate) _failedCleanup.Remove(lease.Path);
    }

    internal async Task ConsumeAsync(ChannelVoiceIngressItem item,
        Func<CancellationToken, Task> consume, CancellationToken cancellationToken)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, item.Spool.Token);
        Exception? primary = null;
        try { await consume(lifetime.Token); }
        catch (Exception exception) { primary = exception; throw; }
        finally
        {
            try { Finish(item.Spool); }
            catch (Exception cleanup) when (primary is not null)
            { throw new AggregateException("Cloak voice admission and owned utterance cleanup failed.", primary, cleanup); }
        }
    }

    internal void CancelAccount(Guid accountId) => DiscardPending(accountId);
    internal void CloseAndDiscardPending() => DiscardPending(null);

    private void DiscardPending(Guid? accountId)
    {
        var discard = new List<CloakSpoolOwnership.Lease>();
        lock (_cleanupGate)
        {
            if (accountId is null) _channel.Writer.TryComplete();
            var keep = new List<ChannelVoiceIngressItem>();
            while (_retained.TryDequeue(out var retained))
                if (accountId is null || retained.Account.Id == accountId) discard.Add(retained.Spool);
                else keep.Add(retained);
            while (_channel.Reader.TryRead(out var item))
                if (accountId is null || item.Account.Id == accountId) discard.Add(item.Spool);
                else keep.Add(item);
            foreach (var item in keep)
                if (!_channel.Writer.TryWrite(item))
                    _retained.Enqueue(item); // A closed writer cannot discard another account's FIFO.
            discard.AddRange(_failedCleanup.Values.Where(item => accountId is null || item.Account == accountId));
        }
        var failures = new List<Exception>();
        foreach (var lease in discard.Distinct())
            try { Finish(lease); }
            catch (Exception exception) { failures.Add(exception); }
        if (failures.Count > 0)
            throw new AggregateException("Cloak voice queue closed, but owned pending spool cleanup failed.", failures);
    }

    private string ResolveOwnedPath(Guid accountId, string path)
    {
        try
        {
            var root = Path.GetFullPath(Path.Combine(settings.MediaRootPath,
                accountId.ToString("N")));
            return CloakSpoolOwnership.Validate(root, path, ".wav", "D");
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
    ChannelVoiceIngressQueue queue,
    ProviderSpeechService speech,
    CloakRuntimeHost cloak,
    ChannelInboxStore inbox,
    ChannelVoiceContextStore contexts,
    ChannelVoiceContextAuthorization authorization,
    DatabaseInitializationReadiness readiness,
    ILogger<ChannelVoiceIngressWorker> logger,
    ChannelVoiceActivityLog? activity = null,
    ChannelKnownNames? knownNames = null,
    ChannelVoicePlaybackStops? stops = null,
    IConfiguration? configuration = null) : BackgroundService
{
    private readonly string? _connectionString = configuration?.GetConnectionString("Postgres");

    // One utterance row of the voice activity log; the transcript itself stays in the inbound event. The owner
    // is the room's, as authorized for this utterance; without one the log finds the route's eligible owner.
    private Task RecordUtteranceAsync(ChannelVoiceIngressItem item, string outcome, Guid? owner, long? sttMs = null,
        int? characters = null) =>
        activity?.RecordAsync(new(owner, item.Account.Id, "utterance",
            item.Utterance.StartedAt ?? item.Utterance.OccurredAt ?? DateTime.UtcNow,
            item.Utterance.ScopeId, item.Utterance.ConversationId, item.Utterance.NativeUserId,
            item.Utterance.EndedAt ?? item.Utterance.OccurredAt, item.Utterance.NativeMessageId,
            Detail: new { outcome, sttMs, characters, turn = item.Utterance.Turn }), CancellationToken.None)
        ?? Task.CompletedTask;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        Exception? primary = null;
        try
        {
            await readiness.WaitAsync(stoppingToken);
            while (!stoppingToken.IsCancellationRequested)
            {
                var item = await queue.ReadAsync(stoppingToken);
                await ProcessAsync(item, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        catch (Exception exception) { primary = exception; throw; }
        finally
        {
            try { queue.CloseAndDiscardPending(); }
            catch (Exception cleanup) when (primary is not null) { throw new AggregateException("Cloak voice worker and queue cleanup failed.", primary, cleanup); }
        }
    }

    internal Task ProcessAsync(ChannelVoiceIngressItem item, CancellationToken cancellationToken) =>
        queue.ConsumeAsync(item, token => ProcessCoreAsync(item, token), cancellationToken);

    private async Task ProcessCoreAsync(ChannelVoiceIngressItem item, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            // Its account stopped while it waited: closing the account cancels a queued utterance just before it leaves
            // the queue. It is given up; only a server that is stopping ends the worker.
            if (item.Spool.Token.IsCancellationRequested) return;
            cancellationToken.ThrowIfCancellationRequested();
        }
        using var requestLifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var registration = item.Context is null ? null
            : contexts.RegisterSessionCancellation(item.Account, item.Context, requestLifetime);
        if (registration is null) return;
        Exception? primary = null;
        try { await ProcessRegisteredAsync(item, requestLifetime, registration, cancellationToken); }
        catch (Exception exception) { primary = exception; throw; }
        finally
        {
            try { await registration.DisposeAsync(); }
            catch (Exception cleanup) when (primary is not null)
            { throw new AggregateException("Voice admission and owned session cancellation both failed.", primary, cleanup); }
        }
    }

    // An allowed speaker's "<agent name> <stop word>" (the binding's list, read with its authority) stops the bot's audio and is otherwise dropped: no room context, no
    // inbound event, no run, and the log line carries no transcript text (docs/channels.md#voice-stop-word).
    private async Task<bool> StopWordAsync(ChannelVoiceIngressItem item, ChannelVoiceContextAuthority authority, string text,
        CancellationToken cancellationToken)
    {
        if (stops is null || _connectionString is null || authority.Route is not { } route
            || authority.StopPhrases is not { } phrases || !ChannelVoiceStopWord.MayBeCommand(text, phrases)) return false;
        var agentName = await ChannelVoiceStopNames.AgentNameAsync(_connectionString, route.OwnerUserId, route.BindingId, cancellationToken);
        if (agentName is null || !ChannelVoiceStopWord.IsCommand(text, agentName, phrases)) return false;
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        var replying = await stops.StopAsync(item.Account.Id, cancellationToken);
        if (logger.IsEnabled(LogLevel.Information))
            logger.LogInformation(
                "Voice stop word from {NativeUserId} on account {AccountId} stopped playback in {StopMs} ms (reply in progress: {Replying})",
                item.Utterance.NativeUserId, item.Account.Id,
                (long)System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds, replying);
        return true;
    }

    // The bridge names a speaker only from its own cache; fill a nameless utterance from the names Harness
    // already stored for that user (ChannelKnownNames). A failed lookup keeps the utterance nameless.
    private async Task<ChannelVoiceIngressItem> WithKnownNamesAsync(ChannelVoiceIngressItem item, Guid owner,
        CancellationToken cancellationToken)
    {
        if (knownNames is null || item.Utterance.NativeUserDisplayName is not null || item.Utterance.NativeUserName is not null)
            return item;
        try
        {
            var (displayName, userName) = await knownNames.ReadAsync(owner, item.Account.Id,
                item.Utterance.ScopeId, item.Utterance.NativeUserId, cancellationToken);
            return displayName is null && userName is null ? item
                : item with { Utterance = item.Utterance with { NativeUserDisplayName = displayName, NativeUserName = userName } };
        }
        catch (Exception exception) when (exception is NpgsqlException or TimeoutException)
        {
            if (logger.IsEnabled(LogLevel.Warning))
                logger.LogWarning(exception, "Known names for voice speaker {NativeUserId} could not be read", item.Utterance.NativeUserId);
            return item;
        }
    }

    private async Task ProcessRegisteredAsync(ChannelVoiceIngressItem item,
        CancellationTokenSource requestLifetime, ChannelVoiceSessionRegistration registration,
        CancellationToken cancellationToken)
    {
        var requestToken = requestLifetime.Token;
        try
        {
            var path = queue.ValidateOwnedPath(item.Account.Id, item.Utterance.AudioPath);
            var target = new ChannelVoiceTarget(item.Utterance.ScopeId, item.Utterance.ConversationId);
            var admission = item.Context is null || !contexts.IsSessionCurrent(item.Account, item.Context) ? null
                : await authorization.ReadAsync(item.Account, target, item.Utterance.NativeUserId, requestToken);
            // Speech is transcribed on the room's binding owner's behalf, never a connection's creator's.
            if (admission is not { CanCollect: true, OwnerUserId: { } roomOwner })
            {
                if (logger.IsEnabled(LogLevel.Information))
                    logger.LogInformation("Ignored unauthorized Cloak voice speaker {NativeUserId} for account {AccountId}",
                        item.Utterance.NativeUserId, item.Account.Id);
                await RecordUtteranceAsync(item, "dropped_not_collected", null);
                return;
            }
            await using var audio = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.Read, 81_920, FileOptions.Asynchronous | FileOptions.SequentialScan);
            var transcriptionStarted = System.Diagnostics.Stopwatch.GetTimestamp();
            var transcription = await speech.TranscribeAsync(roomOwner,
                new(audio, item.Utterance.MediaType, FileName: Path.GetFileName(path)), requestToken);
            var sttMs = (long)System.Diagnostics.Stopwatch.GetElapsedTime(transcriptionStarted).TotalMilliseconds;
            // Atomic acceptance detaches retirement cancellation before durable
            // original-route input begins; accepted input survives a later move.
            var authority = await authorization.ReadAsync(item.Account, target, item.Utterance.NativeUserId, requestToken);
            if (!authority.CanCollect || !contexts.TryAcceptSession(item.Account, item.Context!, registration))
            {
                if (logger.IsEnabled(LogLevel.Information))
                    logger.LogInformation(
                        "Dropped voice utterance from {NativeUserId} on account {AccountId}: {Reason}",
                        item.Utterance.NativeUserId, item.Account.Id,
                        authority.CanCollect ? "voice session ended" : "binding no longer collects this room");
                await RecordUtteranceAsync(item, authority.CanCollect ? "dropped_session_ended" : "dropped_not_collected",
                    authority.OwnerUserId, sttMs, transcription.Text.Length);
                return;
            }
            // No-speech is a successful provider result, with no transcript or
            // agent input to retain. Authority/session checks still precede it.
            if (logger.IsEnabled(LogLevel.Information) && (transcription.Text.Length == 0 || !authority.CanTrigger))
                logger.LogInformation(
                    "Voice utterance from {NativeUserId} on account {AccountId} kept as room context only: {Reason}",
                    item.Utterance.NativeUserId, item.Account.Id,
                    transcription.Text.Length == 0 ? "no speech" : "speaker is not an allowed user of the binding");
            if (authority.CanTrigger && await StopWordAsync(item, authority, transcription.Text, requestToken))
            {
                await RecordUtteranceAsync(item, "stop_word", authority.OwnerUserId, sttMs, null);
                await cloak.ReportVoiceIngressAsync(item.Account, succeeded: true);
                return;
            }
            if (transcription.Text.Length > 0)
            {
                var utterance = (await WithKnownNamesAsync(item, roomOwner, requestToken)).Utterance;
                // The live voice context shows what the agent reads: the emphasis markup when there is any.
                contexts.Append(item.Account, item.Context!, utterance, transcription.EmphasizedText ?? transcription.Text,
                    authority.ContextRoute!);
                if (authority.CanTrigger)
                    await inbox.ReceiveAsync(item.Account, new(
                        utterance.EventKey, "message", "group",
                        new(utterance.ScopeId, utterance.ConversationId, null),
                        utterance.NativeUserId, utterance.NativeUserDisplayName,
                        utterance.NativeMessageId, null, transcription.Text,
                        utterance.OccurredAt, "voice", NativeUserName: utterance.NativeUserName,
                        VoiceOthersSpeaking: utterance.OthersSpeaking,
                        VoiceSpeechMilliseconds: utterance.SpeechMilliseconds, VoiceUnstartedOutboxId: utterance.UnstartedDeliveryId,
                        ContentMarkup: transcription.EmphasizedText), requestToken);
            }
            await RecordUtteranceAsync(item, transcription.Text.Length == 0 ? "no_speech"
                : authority.CanTrigger ? "sent_to_agent" : "room_context", authority.OwnerUserId, sttMs, transcription.Text.Length);
            await cloak.ReportVoiceIngressAsync(item.Account, succeeded: true);
        }
        catch (OperationCanceledException) when (item.Spool.Token.IsCancellationRequested
            || requestLifetime.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            // Expected account or unaccepted-session retirement. The provider
            // and request callbacks still settle before the exact WAV retires.
        }
        // Also a failure that coincides with its account's stop.
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested || item.Spool.Token.IsCancellationRequested)
        {
            await RecordUtteranceAsync(item, "failed", null);
            // What failed the utterance (the database) may fail its warning too. One dropped utterance never ends the
            // worker: an exception leaving a background service stops the whole server.
            try { await cloak.ReportVoiceIngressAsync(item.Account, succeeded: false, exception.Message); }
            catch (Exception persistence)
            {
                if (logger.IsEnabled(LogLevel.Warning))
                    logger.LogWarning(persistence, "The voice warning for Cloak account {AccountId} could not be stored", item.Account.Id);
            }
            if (logger.IsEnabled(LogLevel.Warning))
                logger.LogWarning(exception, "Cloak voice utterance could not be admitted for account {AccountId}", item.Account.Id);
        }
    }
}

internal sealed record ChannelVoiceOutboxItem(
    Guid Id,
    Guid OwnerUserId,
    Guid AccountId,
    int AttemptNumber,
    ChannelVoiceTarget Target,
    string Content,
    bool BindingActive,
    Guid? SourceRunId = null);

/// <summary>One piece of a voice delivery: text to speak, or a generated clip (an attachment id) to play.</summary>
internal readonly record struct ChannelVoiceSegment(string? Text, Guid? Clip);

internal sealed class ChannelVoiceOutboxStore(IConfiguration configuration)
{
    private readonly string _connectionString = configuration.GetConnectionString("Postgres")
        ?? throw new InvalidOperationException(
            "Required configuration 'ConnectionStrings:Postgres' is missing or empty.");
    private readonly OwnerRotation _rotation = new();

    // How long a claimed delivery holds its row before recovery may settle it; each generated clip renews it.
    internal const string LeaseInterval = "30 minutes";

    // Give the opt-in decision endpoint only the triggering utterance of the claimed voice delivery.
    internal async Task<(bool Current, string? Text)> ReadExpressionContextAsync(ChannelVoiceOutboxItem item, CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, item.OwnerUserId, cancellationToken);
        await using var command = new NpgsqlCommand("""
            SELECT LEFT(e.content, @limit)
            FROM channel_voice_outbox o
            LEFT JOIN runs r ON r.id=o.source_run_id AND r.owner_user_id=o.owner_user_id
            LEFT JOIN channel_inbound_events e ON e.id=r.channel_origin_event_id AND e.owner_user_id=o.owner_user_id
                AND e.account_id=o.account_id AND e.binding_id=o.binding_id
                AND e.kind='message' AND e.channel_mode='voice' AND e.status='admitted'
            WHERE o.id=@id AND o.owner_user_id=@owner AND o.status='playing' AND o.attempt_count=@attempt
              AND harness_channel_lineage_current(o.binding_id, o.route_generation, o.connection_generation);
            """, ownerDb.Connection);
        command.Parameters.AddWithValue("id", item.Id);
        command.Parameters.AddWithValue("owner", item.OwnerUserId);
        command.Parameters.AddWithValue("attempt", item.AttemptNumber);
        command.Parameters.AddWithValue("limit", VoiceExpressionSelector.MaximumContextCharacters);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return (false, null);
        return (true, reader.IsDBNull(0) ? null : reader.GetString(0));
    }

    /// <summary>What a failed run says in voice.</summary>
    internal const string FailureNotice = "Harness could not complete that request.";

    /// <summary>
    /// Begins the delivery of a run that is still streaming, when its first piece of speech is ready
    /// (docs/channels.md#incremental-speech): the row the terminal projection would make later, with the reply's start
    /// as its content until the delivery ends. Only for a visible voice turn that is still running, decided under the
    /// run's row lock: coalescing takes the same lock and never supersedes a run that has this row, so what is spoken
    /// is never taken back. False when the run is no such turn (any more) or already has its row. Only for a run of
    /// one of <paramref name="providerTypes"/> (providers whose tools run through Harness; the reply of a provider that
    /// runs tools inside its own process is spoken when its run has ended), and not for a run that has paused for its
    /// provider (its stream may repeat what it wrote).
    /// </summary>
    internal async Task<bool> BeginLiveAsync(Guid owner, Guid run, string content, string[] providerTypes,
        CancellationToken cancellationToken)
    {
        const string sql = """
            WITH live AS MATERIALIZED (
                SELECT r.id AS run_id, r.owner_user_id, r.created_at, e.id AS event_id, e.account_id, e.binding_id,
                       e.native_scope_id, e.native_conversation_id
                FROM runs r
                INNER JOIN channel_inbound_events e
                  ON e.id=r.channel_origin_event_id AND e.owner_user_id=r.owner_user_id
                WHERE r.id=@run AND r.owner_user_id=@owner AND r.status='running' AND r.transcript_hidden_by IS NULL
                  AND r.provider_wait_since IS NULL AND r.provider_type=ANY(@providers)
                  AND e.status='admitted' AND e.kind='message' AND e.channel_mode='voice'
                FOR NO KEY UPDATE OF r
            )
            INSERT INTO channel_voice_outbox (
                id, owner_user_id, account_id, binding_id, source_event_id, source_run_id,
                native_scope_id, native_conversation_id, content, created_at)
            SELECT gen_random_uuid(), live.owner_user_id, live.account_id, live.binding_id, live.event_id, live.run_id,
                   live.native_scope_id, live.native_conversation_id, @content, live.created_at
            FROM live
            ON CONFLICT DO NOTHING
            RETURNING 1;
            """;
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, owner, cancellationToken);
        await using var command = new NpgsqlCommand(sql, ownerDb.Connection);
        command.Parameters.AddWithValue("owner", owner);
        command.Parameters.AddWithValue("run", run);
        command.Parameters.AddWithValue("content", content);
        command.Parameters.AddWithValue("providers", providerTypes);
        return await command.ExecuteScalarAsync(cancellationToken) is not null;
    }

    /// <summary>
    /// Gives a claimed delivery back before anything of it was handed to the bridge (its run paused for its provider):
    /// the row is queued again and, with no stream held for it, is claimed when the run has ended and spoken from the
    /// stored reply. False when the delivery no longer holds the row unmarked.
    /// </summary>
    internal async Task<bool> ReleaseAsync(ChannelVoiceOutboxItem item, CancellationToken cancellationToken)
    {
        const string sql = """
            UPDATE channel_voice_outbox
            SET status='queued', lease_until=NULL, updated_at=clock_timestamp()
            WHERE id=@id AND owner_user_id=@owner AND status='playing' AND attempt_count=@attempt AND first_audio_at IS NULL
            """;
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, item.OwnerUserId, cancellationToken);
        await using var command = new NpgsqlCommand(sql, ownerDb.Connection);
        command.Parameters.AddWithValue("id", item.Id);
        command.Parameters.AddWithValue("owner", item.OwnerUserId);
        command.Parameters.AddWithValue("attempt", item.AttemptNumber);
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    internal async Task ProjectTerminalRunsAsync(CancellationToken cancellationToken, IReadOnlyList<Guid>? owners = null)
    {
        const string sql = $$"""
            -- Each run is projected once: the runs not yet projected are chosen first, by one index probe each
            -- (channel_voice_outbox_source_run_idx), so a projected run costs neither a reply read, the lineage
            -- trigger nor a conflict check on every idle pass. ON CONFLICT still settles a concurrent pass.
            WITH pending AS MATERIALIZED (
                SELECT r.id AS run_id, r.owner_user_id, r.status, r.created_at, e.id AS event_id, e.account_id,
                       e.binding_id, e.native_scope_id, e.native_conversation_id
                FROM runs r
                INNER JOIN channel_inbound_events e
                  ON e.id=r.channel_origin_event_id
                 AND e.owner_user_id=r.owner_user_id
                WHERE r.owner_user_id=@owner
                  AND e.status='admitted' AND e.kind='message' AND e.channel_mode='voice'
                  AND r.status IN ('succeeded','failed')
                  AND NOT EXISTS (SELECT 1 FROM channel_voice_outbox projected
                      WHERE projected.source_run_id=r.id AND projected.owner_user_id=r.owner_user_id)
            )
            INSERT INTO channel_voice_outbox (
                id, owner_user_id, account_id, binding_id, source_event_id,
                source_run_id,
                native_scope_id, native_conversation_id, content, created_at)
            SELECT gen_random_uuid(), pending.owner_user_id, pending.account_id, pending.binding_id, pending.event_id,
                   pending.run_id,
                   pending.native_scope_id, pending.native_conversation_id,
                   CASE WHEN pending.status='succeeded' THEN terminal.content
                        ELSE '{{FailureNotice}}' END,
                   pending.created_at
            FROM pending
            LEFT JOIN LATERAL (
                SELECT content FROM messages
                WHERE run_id=pending.run_id AND owner_user_id=pending.owner_user_id AND role='assistant'
                ORDER BY run_sequence DESC, created_at DESC, id DESC LIMIT 1
            ) terminal ON TRUE
            WHERE pending.status <> 'succeeded' OR terminal.content IS NOT NULL
            ON CONFLICT DO NOTHING;
            """;
        foreach (var owner in owners ?? await ActiveOwnersAsync(cancellationToken))
        {
            await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, owner, cancellationToken);
            await using var command = new NpgsqlCommand(sql, ownerDb.Connection);
            command.Parameters.AddWithValue("owner", owner);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    /// <summary>The owners one idle pass visits: its projection and its claim share this read.</summary>
    internal Task<IReadOnlyList<Guid>> ActiveOwnersAsync(CancellationToken cancellationToken) =>
        ChannelOwners.ActiveAsync(_connectionString, cancellationToken);

    /// <param name="busyAccounts">Accounts with a delivery in progress: each account plays one reply at a time.</param>
    /// <param name="liveRuns">Running runs whose stream this process holds: only their rows are claimable before the run ends.</param>
    internal async Task<ChannelVoiceOutboxItem?> ClaimAsync(CancellationToken cancellationToken, IReadOnlyList<Guid>? owners = null,
        Guid[]? busyAccounts = null, Guid[]? liveRuns = null) =>
        await _rotation.ClaimAsync(owners ?? await ActiveOwnersAsync(cancellationToken),
            owner => ClaimAsync(owner, busyAccounts ?? [], liveRuns ?? [], cancellationToken));

    // Before each claim, in its transaction: a playback whose lease ran out is recovered. Without the first-audio marker
    // nothing was handed to the bridge: the reply was never heard, and is not replayed this late. It follows the outbox
    // lock order (ChannelOutboxStore.ExpireSql): every row it changes is locked in id order first, as route settlement
    // (ChannelRouteLifecycle.SettleDeliverySql) locks the voice rows it changes, and it runs before the claim, whose
    // candidate skips locked rows, so the claim holds no row while it waits.
    internal const string RecoverSql = """
        WITH locked AS MATERIALIZED (
            SELECT id FROM channel_voice_outbox
            WHERE owner_user_id=@owner AND status='playing' AND lease_until < clock_timestamp()
            ORDER BY id
            FOR UPDATE
        )
        UPDATE channel_voice_outbox
        SET status=CASE WHEN first_audio_at IS NULL THEN 'skipped' ELSE 'indeterminate' END,
            lease_until=NULL,
            last_error=CASE WHEN first_audio_at IS NULL
                THEN 'Harness restarted before voice playback began; the response was not played.'
                ELSE 'Harness restarted while voice playback was in progress; playback completion is unknown.' END,
            updated_at=clock_timestamp()
        WHERE id=ANY(ARRAY(SELECT id FROM locked)) AND status='playing' AND lease_until < clock_timestamp();
        """;

    // A visible older queued head remains ordered even while an administrative
    // delete locks it and may roll back. Independent account heads stay eligible.
    private async Task<ChannelVoiceOutboxItem?> ClaimAsync(
        Guid owner,
        Guid[] busyAccounts,
        Guid[] liveRuns,
        CancellationToken cancellationToken)
    {
        const string sql = $$"""
            WITH candidate AS (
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
                         AND harness_channel_lineage_current(o.binding_id, o.route_generation, o.connection_generation)
                         AS binding_active
                FROM channel_voice_outbox o
                INNER JOIN channel_accounts a
                  ON a.id=o.account_id
                INNER JOIN channel_bindings b
                  ON b.id=o.binding_id AND b.owner_user_id=o.owner_user_id
                WHERE o.owner_user_id=@owner AND o.status='queued'
                  AND o.account_id <> ALL(@busy)
                  -- A delivery begun while its run streams (BeginLiveAsync) is fed by that stream: without it (after a
                  -- restart) the row waits for the run to end and is then delivered from the stored messages.
                  AND (o.source_run_id IS NULL OR o.source_run_id = ANY(@live) OR NOT EXISTS (
                      SELECT 1 FROM runs r WHERE r.id=o.source_run_id AND r.owner_user_id=o.owner_user_id
                        AND r.status IN ('queued','running')))
                  AND NOT EXISTS (
                      SELECT 1 FROM channel_voice_outbox earlier
                      WHERE earlier.account_id=o.account_id AND earlier.owner_user_id=o.owner_user_id
                        AND earlier.status='queued'
                        AND (earlier.created_at, earlier.source_run_id IS NOT NULL,
                             COALESCE(earlier.source_run_id, '00000000-0000-0000-0000-000000000000'::uuid), earlier.id)
                          < (o.created_at, o.source_run_id IS NOT NULL,
                             COALESCE(o.source_run_id, '00000000-0000-0000-0000-000000000000'::uuid), o.id))
                ORDER BY o.created_at, o.source_run_id NULLS FIRST, o.id
                FOR UPDATE OF o SKIP LOCKED LIMIT 1
            )
            UPDATE channel_voice_outbox o
            SET status='playing', attempt_count=attempt_count+1,
                lease_until=clock_timestamp()+interval '{{LeaseInterval}}',
                updated_at=clock_timestamp()
            FROM candidate WHERE o.id=candidate.id
            RETURNING o.id, o.owner_user_id, o.account_id, o.attempt_count,
                      o.native_scope_id, o.native_conversation_id, o.content,
                      candidate.binding_active, o.source_run_id;
            """;
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, owner, cancellationToken);
        // One round trip: the recovery, then the claim.
        await using var batch = new NpgsqlBatch(ownerDb.Connection, ownerDb.Transaction);
        var recover = new NpgsqlBatchCommand(RecoverSql);
        recover.Parameters.AddWithValue("owner", owner);
        var claim = new NpgsqlBatchCommand(sql);
        claim.Parameters.AddWithValue("owner", owner);
        claim.Parameters.AddWithValue("busy", busyAccounts);
        claim.Parameters.AddWithValue("live", liveRuns);
        batch.BatchCommands.Add(recover);
        batch.BatchCommands.Add(claim);
        await using var reader = await batch.ExecuteReaderAsync(cancellationToken);
        while (reader.FieldCount == 0 && await reader.NextResultAsync(cancellationToken))
        {
        }
        if (!await reader.ReadAsync(cancellationToken)) return null;
        return new(reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(2),
            reader.GetInt32(3), new(reader.GetString(4), reader.GetString(5)),
            reader.GetString(6), reader.GetBoolean(7), reader.IsDBNull(8) ? null : reader.GetGuid(8));
    }

    /// <summary>
    /// What the delivery plays, in its run's output order (docs/channels.md#generated-audio): the reply, or, when the
    /// run made clips with generate_audio, everything from the text that leads up to the first clip, each clip at its call,
    /// between the text before and after it. Only clips published on the run's messages play, at most the attachments one
    /// message may carry. A failed run's notice comes last.
    /// </summary>
    internal async Task<IReadOnlyList<ChannelVoiceSegment>> ReadPlaybackAsync(ChannelVoiceOutboxItem item, CancellationToken cancellationToken)
    {
        if (item.SourceRunId is not { } run) return [new(item.Content, null)];
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, item.OwnerUserId, cancellationToken);
        await using var command = new NpgsqlCommand($$"""
            WITH clips AS MATERIALIZED (
                SELECT t.run_sequence, t.sequence, a.id FROM message_attachments a
                JOIN tool_executions t ON t.id=a.source_tool_execution_id AND t.owner_user_id=a.owner_user_id
                    AND t.conversation_id=a.conversation_id
                WHERE t.run_id=@run AND t.owner_user_id=@owner AND t.provider_tool_name='{{GenerateAudioTool.Name}}'
                  AND t.status='succeeded' AND a.kind='audio' AND a.message_id IS NOT NULL
                ORDER BY t.run_sequence, t.sequence, a.id
                LIMIT {{AttachmentLimits.MaxFilesPerTurn}}
            ), start AS (
                SELECT COALESCE(
                    (SELECT max(m.run_sequence) FROM messages m
                     WHERE m.run_id=@run AND m.owner_user_id=@owner AND m.role='assistant'
                       AND m.run_sequence < (SELECT min(run_sequence) FROM clips)),
                    (SELECT min(run_sequence) FROM clips)) AS run_sequence
            )
            SELECT run_sequence, sequence, id, NULL::text FROM clips
            UNION ALL
            SELECT m.run_sequence, 0, NULL, m.content FROM messages m, start
            WHERE m.run_id=@run AND m.owner_user_id=@owner AND m.role='assistant' AND m.run_sequence >= start.run_sequence
            ORDER BY 1, 2;
            SELECT r.status, (SELECT content FROM messages
                WHERE run_id=r.id AND owner_user_id=r.owner_user_id AND role='assistant'
                ORDER BY run_sequence DESC, created_at DESC, id DESC LIMIT 1)
            FROM runs r WHERE r.id=@run AND r.owner_user_id=@owner;
            """, ownerDb.Connection);
        command.Parameters.AddWithValue("run", run);
        command.Parameters.AddWithValue("owner", item.OwnerUserId);
        var segments = new List<ChannelVoiceSegment>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            segments.Add(reader.IsDBNull(2) ? new(reader.GetString(3), null) : new(null, reader.GetGuid(2)));
        await reader.NextResultAsync(cancellationToken);
        // The stored reply, as the terminal projection reads it: a row begun while its run streamed holds only the
        // reply's start. A run that neither succeeded nor failed (cancelled before it was spoken) says nothing more.
        // A run this owner cannot read (none: the row's run is its own and deleting it deletes the row) gives nothing of
        // its own; the row says what it holds, as a row without a run does.
        string? status = null;
        var found = await reader.ReadAsync(cancellationToken);
        if (found) status = reader.GetString(0);
        var reply = !found ? item.Content : status switch
        {
            "succeeded" => reader.IsDBNull(1) ? item.Content : reader.GetString(1),
            "failed" => FailureNotice,
            _ => null
        };
        if (segments.Count == 0) return reply is null ? [] : [new(reply, null)];
        if (status == "failed") segments.Add(new(reply, null));
        return segments;
    }

    /// <summary>
    /// Extends a playing delivery's lease as its claim set it; false when the delivery no longer holds its row (recovery,
    /// route settlement or an administrative change settled it), when nothing more may be played.
    /// </summary>
    internal async Task<bool> RenewLeaseAsync(ChannelVoiceOutboxItem item, CancellationToken cancellationToken)
    {
        const string sql = $$"""
            UPDATE channel_voice_outbox
            SET lease_until=clock_timestamp()+interval '{{LeaseInterval}}', updated_at=clock_timestamp()
            WHERE id=@id AND owner_user_id=@owner AND status='playing' AND attempt_count=@attempt
            """;
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, item.OwnerUserId, cancellationToken);
        await using var command = new NpgsqlCommand(sql, ownerDb.Connection);
        command.Parameters.AddWithValue("id", item.Id);
        command.Parameters.AddWithValue("owner", item.OwnerUserId);
        command.Parameters.AddWithValue("attempt", item.AttemptNumber);
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    /// <summary>The run's status, for a delivery that follows its stream; null when the run is gone.</summary>
    internal async Task<string?> ReadRunStatusAsync(ChannelVoiceOutboxItem item, CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, item.OwnerUserId, cancellationToken);
        await using var command = new NpgsqlCommand(
            "SELECT status FROM runs WHERE id=@run AND owner_user_id=@owner", ownerDb.Connection);
        command.Parameters.AddWithValue("run", item.SourceRunId!.Value);
        command.Parameters.AddWithValue("owner", item.OwnerUserId);
        return await command.ExecuteScalarAsync(cancellationToken) as string;
    }

    /// <summary>
    /// The clips generate_audio has made so far for these calls of the run, in call order: a delivery that follows the
    /// run's stream plays each when its call has finished, before the clip is published on the next message.
    /// </summary>
    internal async Task<IReadOnlyList<Guid>> ReadRunClipsAsync(ChannelVoiceOutboxItem item, string[] providerCallIds,
        CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, item.OwnerUserId, cancellationToken);
        await using var command = new NpgsqlCommand($$"""
            SELECT a.id FROM message_attachments a
            JOIN tool_executions t ON t.id=a.source_tool_execution_id AND t.owner_user_id=a.owner_user_id
                AND t.conversation_id=a.conversation_id
            WHERE t.run_id=@run AND t.owner_user_id=@owner AND t.provider_tool_name='{{GenerateAudioTool.Name}}'
              AND t.provider_call_id=ANY(@calls) AND t.status='succeeded' AND a.kind='audio'
            ORDER BY t.run_sequence, t.sequence, a.id
            LIMIT {{AttachmentLimits.MaxFilesPerTurn}}
            """, ownerDb.Connection);
        command.Parameters.AddWithValue("calls", providerCallIds);
        command.Parameters.AddWithValue("run", item.SourceRunId!.Value);
        command.Parameters.AddWithValue("owner", item.OwnerUserId);
        var clips = new List<Guid>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) clips.Add(reader.GetGuid(0));
        return clips;
    }

    internal async Task<byte[]?> ReadClipAsync(ChannelVoiceOutboxItem item, Guid attachmentId, CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, item.OwnerUserId, cancellationToken);
        await using var command = new NpgsqlCommand(
            $"SELECT {AttachmentSql.Content} FROM message_attachments a WHERE a.id=@id AND a.owner_user_id=@owner", ownerDb.Connection);
        command.Parameters.AddWithValue("id", attachmentId);
        command.Parameters.AddWithValue("owner", item.OwnerUserId);
        return await command.ExecuteScalarAsync(cancellationToken) as byte[];
    }

    // The transcript heard so far and when its audio stopped (NULL: a segment may be playing). See
    // ChannelReplySceneReader.HeardEndSql.
    internal async Task RecordHeardAsync(ChannelVoiceOutboxItem item, DateTime? audioEndedAt, string heard,
        CancellationToken cancellationToken)
    {
        const string sql = """
            UPDATE channel_voice_outbox SET audio_ended_at=@ended, heard_content=@heard, updated_at=clock_timestamp()
            WHERE id=@id AND owner_user_id=@owner AND status='playing' AND attempt_count=@attempt;
            """;
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, item.OwnerUserId, cancellationToken);
        await using var command = new NpgsqlCommand(sql, ownerDb.Connection);
        command.Parameters.AddWithValue("id", item.Id);
        command.Parameters.AddWithValue("owner", item.OwnerUserId);
        command.Parameters.AddWithValue("attempt", item.AttemptNumber);
        command.Parameters.Add("ended", NpgsqlDbType.TimestampTz).Value = (object?)audioEndedAt ?? DBNull.Value;
        ChannelInboxStore.AddNullableText(command, "heard", heard.Length == 0 ? null : heard);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    internal async Task MarkSpeakingAsync(ChannelVoiceOutboxItem item, CancellationToken cancellationToken)
    {
        const string sql = """
            UPDATE channel_voice_outbox SET audio_ended_at=NULL, updated_at=clock_timestamp()
            WHERE id=@id AND owner_user_id=@owner AND status='playing' AND attempt_count=@attempt AND audio_ended_at IS NOT NULL;
            """;
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, item.OwnerUserId, cancellationToken);
        await using var command = new NpgsqlCommand(sql, ownerDb.Connection);
        command.Parameters.AddWithValue("id", item.Id);
        command.Parameters.AddWithValue("owner", item.OwnerUserId);
        command.Parameters.AddWithValue("attempt", item.AttemptNumber);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>
    /// The first-audio marker: set by compare-and-set immediately before the claimed delivery hands its
    /// first audio to the bridge (where it may still wait for the room to fall quiet). Restart recovery
    /// reads it: a delivery interrupted before it was set was never heard and is skipped, one after it is
    /// indeterminate. False when the delivery no longer holds the row unmarked (recovery or an
    /// administrative change settled it meanwhile), or when its lineage was fenced since the claim (a
    /// demotion or a closed binding during synthesis, spec 10.3): then the row is skipped here, in the
    /// same statement, and nothing may be played.
    /// </summary>
    internal async Task<bool> MarkFirstAudioAsync(ChannelVoiceOutboxItem item, CancellationToken cancellationToken)
    {
        const string sql = """
            WITH marked AS (
                UPDATE channel_voice_outbox
                SET first_audio_at=clock_timestamp(), updated_at=clock_timestamp()
                WHERE id=@id AND owner_user_id=@owner AND status='playing' AND attempt_count=@attempt AND first_audio_at IS NULL
                  AND harness_channel_lineage_current(binding_id, route_generation, connection_generation)
                RETURNING 1
            ), fenced AS (
                UPDATE channel_voice_outbox
                SET status='skipped', lease_until=NULL, completed_at=clock_timestamp(),
                    last_error='The channel route closed before voice playback began; the response was not played.',
                    updated_at=clock_timestamp()
                WHERE id=@id AND owner_user_id=@owner AND status='playing' AND attempt_count=@attempt AND first_audio_at IS NULL
                  AND NOT harness_channel_lineage_current(binding_id, route_generation, connection_generation)
                RETURNING 1
            )
            SELECT EXISTS (SELECT 1 FROM marked);
            """;
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, item.OwnerUserId, cancellationToken);
        await using var command = new NpgsqlCommand(sql, ownerDb.Connection);
        command.Parameters.AddWithValue("id", item.Id);
        command.Parameters.AddWithValue("owner", item.OwnerUserId);
        command.Parameters.AddWithValue("attempt", item.AttemptNumber);
        return await command.ExecuteScalarAsync(cancellationToken) is true;
    }

    internal async Task CompleteAsync(
        ChannelVoiceOutboxItem item,
        string status,
        string? error,
        CancellationToken cancellationToken,
        // The confirmed playback transcript, when at least one segment completed.
        string? content = null)
    {
        if (status is not ("played" or "skipped" or "indeterminate"))
            throw new ArgumentOutOfRangeException(nameof(status));
        const string sql = """
            UPDATE channel_voice_outbox
            SET status=@status, lease_until=NULL, last_error=@error, content=COALESCE(@content, content),
                completed_at=clock_timestamp(), updated_at=clock_timestamp()
            WHERE id=@id AND owner_user_id=@owner AND status='playing' AND attempt_count=@attempt;
            """;
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, item.OwnerUserId, cancellationToken);
        await using var command = new NpgsqlCommand(sql, ownerDb.Connection);
        command.Parameters.AddWithValue("id", item.Id);
        command.Parameters.AddWithValue("owner", item.OwnerUserId);
        command.Parameters.AddWithValue("attempt", item.AttemptNumber);
        command.Parameters.AddWithValue("status", status);
        ChannelInboxStore.AddNullableText(command, "error", error is null
            ? null : ChannelInboxStore.Bound(error, 1_000));
        ChannelInboxStore.AddNullableText(command, "content", string.IsNullOrEmpty(content) ? null : content);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}

/// <summary>
/// The bridge playback a voice delivery drives (<see cref="CloakRuntimeHost"/>), so the delivery's order and its stop are
/// testable without a bridge process.
/// </summary>
internal interface IChannelVoicePlayer
{
    /// <summary>Ownership transfers at entry; null when the account cannot take new audio.</summary>
    Task<CloakSpoolOwnership.Lease?> ReserveOwnedAudioAsync(Guid accountId, string audioPath, CancellationToken cancellationToken);

    Task<ChannelVoiceSession> ReadPlaybackSessionAsync(Guid accountId, CancellationToken cancellationToken);

    /// <summary>Plays the spool and completes when it has played; awaitQuiet holds it until the room is quiet.</summary>
    /// <param name="continues">More of the same reply may follow: the bridge keeps music ducked and waiting meanwhile.</param>
    Task<ChannelVoicePlayback> PlayOwnedAudioAsync(Guid accountId, ChannelVoiceTarget target, CloakSpoolOwnership.Lease spool,
        CancellationToken cancellationToken, bool awaitQuiet = false, bool continues = false, Guid? firstDeliveryId = null);

    /// <summary>Sets the account's warning that a reply could not be spoken (its failure), or clears it (null).</summary>
    Task ReportVoiceSpeechAsync(Guid accountId, string? failure);
}

internal sealed class ChannelVoiceOutboxWorker(
    ChannelVoiceOutboxStore store,
    ChannelVoiceOutboxWakeSignal wakeSignal,
    IChannelVoicePlayer cloak,
    ProviderSpeechService speech,
    CloakAdapterSettings settings,
    DatabaseInitializationReadiness readiness,
    ILogger<ChannelVoiceOutboxWorker> logger,
    ChannelVoiceActivityLog? activity = null,
    ChannelVoicePlaybackStops? stops = null,
    ChannelVoiceLiveReplies? liveReplies = null,
    ProviderPluginDescriptorCatalog? providerPlugins = null,
    VoiceExpressionSelector? expressions = null) : BackgroundService
{
    internal const int MaxSpokenResponseCharacters = 4_000;
    internal const string TruncationNotice =
        "\n\nThe response was shortened for voice. The full response is available in the Harness transcript.";
    // Incremental speech (docs/channels.md#incremental-speech). A segment after the first groups the pieces that are
    // ready, up to the characters whose synthesis, at the slowest rate this reply has measured, takes this share of
    // the previous segment's audio, and never more than the maximum.
    internal const int MaximumSegmentCharacters = 600;
    internal const double SegmentSynthesisShare = 0.6;
    // Until a reply has measured its own: the 95th percentile of this deployment's history,
    // and a short audio length per character.
    internal const double AssumedSynthesisMsPerCharacter = 34;
    internal const double AssumedAudioMsPerCharacter = 54;
    /// <summary>Silence between two parts of one reply, measured by the bridge, above which the pause counts as audible.</summary>
    internal const int AudiblePauseMs = 300;
    // A segment that starts this long after the one before it ended waits for the room to fall quiet again.
    internal TimeSpan QuietAgainAfter { get; set; } = TimeSpan.FromSeconds(1.5);
    // While a delivery waits on its run (a tool call): how often it renews its claim and rereads the run.
    private static readonly TimeSpan LiveRecheck = TimeSpan.FromSeconds(20);
    // One delivery per account; this many accounts at once.
    private const int MaximumConcurrentDeliveries = 16;

    // Runs of these providers may be spoken while they stream: their tools run through Harness, so every tool call of a
    // turn is known when the turn's text is settled. A provider that runs tools inside its own process is spoken whole.
    private string[] StreamedProviderTypes => providerPlugins is null ? [] : [.. providerPlugins.All
        .Where(descriptor => descriptor.Supports(ProviderCapabilities.DeferredToolExecution)
            && !descriptor.Supports(ProviderCapabilities.InlineToolExecution))
        .Select(descriptor => descriptor.Type)];

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await readiness.WaitAsync(stoppingToken);
        // A delivery can wait on its run (a tool call), so deliveries run beside the loop: one per account at a time,
        // accounts beside each other.
        var delivering = new Dictionary<Guid, Task>();
        // One pending wait at a time: an abandoned one would take the next signal.
        Task<bool>? wake = null;
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                ChannelVoiceOutboxItem? item = null;
                try
                {
                    foreach (var account in delivering.Where(pair => pair.Value.IsCompleted).Select(pair => pair.Key).ToArray())
                        delivering.Remove(account);
                    await BeginLiveRepliesAsync(stoppingToken);
                    var owners = await store.ActiveOwnersAsync(stoppingToken);
                    await store.ProjectTerminalRunsAsync(stoppingToken, owners);
                    item = delivering.Count >= MaximumConcurrentDeliveries ? null
                        : await store.ClaimAsync(stoppingToken, owners, delivering.Keys.ToArray(), liveReplies?.BegunRuns());
                    if (item is null)
                    {
                        wake ??= wakeSignal.WaitAsync(wakeSignal.Idle(TimeSpan.FromSeconds(1)), stoppingToken);
                        await Task.WhenAny(delivering.Values.Append(wake));
                        if (wake.IsCompleted)
                        {
                            await wake;
                            wake = null;
                        }
                        continue;
                    }
                    delivering.Add(item.AccountId, DeliverClaimedAsync(item, stoppingToken));
                }
                catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
                {
                    if (logger.IsEnabled(LogLevel.Warning))
                        logger.LogWarning(exception, "Voice delivery {DeliveryId} failed", item?.Id);
                    await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        finally { await Task.WhenAll(delivering.Values); }
    }

    // Each run whose first piece of speech is ready gets its delivery row now, if it is a voice turn that is still
    // running and its provider runs tools through Harness; any other run is forgotten here.
    internal async Task BeginLiveRepliesAsync(CancellationToken cancellationToken)
    {
        if (liveReplies is null) return;
        liveReplies.Sweep();
        var requests = liveReplies.TakeBeginRequests();
        if (requests.Count == 0) return;
        var providers = StreamedProviderTypes;
        foreach (var reply in requests)
        {
            var began = false;
            try
            {
                began = reply.FirstText is { } first
                    && await store.BeginLiveAsync(reply.OwnerUserId, reply.RunId, first, providers, cancellationToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                // The reply is then spoken when its run has ended (the terminal projection).
                if (logger.IsEnabled(LogLevel.Warning))
                    logger.LogWarning(exception, "The voice delivery of run {RunId} could not begin while it streams", reply.RunId);
            }
            if (began) reply.MarkBegun();
            else liveReplies.Drop(reply);
        }
    }

    // Never throws: a failed delivery is recorded as indeterminate.
    private async Task DeliverClaimedAsync(ChannelVoiceOutboxItem item, CancellationToken stoppingToken)
    {
        try
        {
            // Off the claim loop's thread at once.
            await Task.Yield();
            await DeliverAsync(item, stoppingToken);
        }
        catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
        {
            if (logger.IsEnabled(LogLevel.Warning))
                logger.LogWarning(exception, "Voice delivery {DeliveryId} failed", item.Id);
            try { await store.CompleteAsync(item, "indeterminate", exception.Message, stoppingToken); }
            catch (Exception persistenceException)
            {
                if (logger.IsEnabled(LogLevel.Warning))
                    logger.LogWarning(persistenceException, "Voice delivery {DeliveryId} outcome could not be persisted", item.Id);
            }
        }
        catch (OperationCanceledException) { }
        finally { wakeSignal.Signal(); }
    }

    // What one delivery did, for the voice activity log (agent_speech).
    private sealed class SpokenReply
    {
        internal string Outcome = "failed";
        // False for a delivery given back unplayed (its run paused): the later delivery records the reply.
        internal bool Record = true;
        internal bool Incremental;
        internal int Chunks;
        internal int ChunksPlayed;
        internal int Clips;
        internal int ClipsPlayed;
        internal int Characters;
        // Only the playback consumer appends, after the bridge confirms each segment. A generated clip
        // has no known transcript and must not turn planned trailing text into a heard question.
        internal readonly StringBuilder Transcript = new();
        internal bool LastWasClip;
        internal long SynthesisMs;
        internal bool ExpressionDecided;
        internal long? ExpressionMs;
        internal VoiceSynthesisDecision? VoiceDecision;
        internal int UnacknowledgedGainChunks;
        // Silence between consecutive speech segments, as the bridge timed their playback.
        internal long PauseMaxMs;
        internal long PauseTotalMs;
        internal int AudiblePauses;
        internal VoicePlaybackTiming? First;
        internal DateTime? EndedAt;
    }

    internal async Task DeliverAsync(
        ChannelVoiceOutboxItem item,
        CancellationToken cancellationToken)
    {
        var reply = new SpokenReply();
        var live = liveReplies?.Find(item.SourceRunId);
        try
        {
            if (!item.BindingActive)
            {
                reply.Outcome = "skipped_binding_inactive";
                await store.CompleteAsync(item, "skipped",
                    "The source voice binding or account is no longer active.",
                    cancellationToken);
            }
            else await DeliverPlaybackAsync(item, reply, live, cancellationToken);
        }
        finally
        {
            if (live is not null) liveReplies!.Drop(live);
            if (activity is not null && reply.Record)
                await activity.RecordAsync(new(item.OwnerUserId, item.AccountId, "agent_speech",
                    reply.First?.StartedAt ?? DateTime.UtcNow, item.Target.ScopeId, item.Target.ConversationId,
                    EndedAt: reply.EndedAt, OutboxId: item.Id,
                    Detail: new
                    {
                        outcome = reply.Outcome,
                        chunks = reply.Chunks,
                        chunksPlayed = reply.ChunksPlayed,
                        clips = reply.Clips,
                        clipsPlayed = reply.ClipsPlayed,
                        characters = reply.Characters,
                        synthesisMs = reply.SynthesisMs,
                        expressionMs = reply.ExpressionMs,
                        unacknowledgedGainChunks = reply.UnacknowledgedGainChunks,
                        deadAirWaitMs = reply.First?.WaitedMs,
                        deadAirOutcome = reply.First?.WaitOutcome,
                        attempt = item.AttemptNumber,
                        // Spoken while its run streamed; the silence between its parts as the bridge timed them.
                        incremental = reply.Incremental,
                        pauseMaxMs = reply.PauseMaxMs,
                        pauseTotalMs = reply.PauseTotalMs,
                        audiblePauses = reply.AudiblePauses
                    }), CancellationToken.None);
        }
    }

    // Where a delivery's segments come from: a running run's stream, or a finished run's stored reply.
    private interface ISegmentSource
    {
        /// <summary>
        /// The next segment in the run's output order; null when the reply has ended (or <see cref="Lost"/>,
        /// <see cref="Paused"/>). A speech segment is one piece, joined by the following pieces that are ready while
        /// the whole stays within <paramref name="room"/> characters. Joined: it directly follows another speech
        /// segment (no tool call or clip between), so the silence before it is a pause inside continuous speech.
        /// </summary>
        Task<(ChannelVoiceSegment Segment, bool Joined)?> NextAsync(int room, CancellationToken cancellationToken);
        /// <summary>Whether more of this reply may follow the segment last returned.</summary>
        bool MayContinue { get; }
        /// <summary>How the row ends when every segment has played: its error note (null: played in full).</summary>
        string? EndNote { get; }
        /// <summary>The delivery no longer holds its row (recovery or route settlement took it): nothing more is played.</summary>
        bool Lost { get; }
        /// <summary>The run paused for its provider: the delivery ends here.</summary>
        bool Paused { get; }
        /// <summary>Completes when the run reaches a tool call after a segment: speech before it may start, the pause after it is the tool's.</summary>
        Task Break { get; }
    }

    // A finished run's planned segments (PlanSegments), each text cut into pieces.
    private sealed class PlannedSource(IReadOnlyList<ChannelVoiceSegment> planned) : ISegmentSource
    {
        private readonly Queue<string> _pieces = new();
        private int _index;
        private bool _joined;

        public bool MayContinue => _pieces.Count > 0 || _index < planned.Count;
        public string? EndNote => null;
        public bool Lost => false;
        public bool Paused => false;
        public Task Break => Task.Delay(Timeout.Infinite, CancellationToken.None);

        public Task<(ChannelVoiceSegment Segment, bool Joined)?> NextAsync(int room, CancellationToken cancellationToken)
        {
            while (_pieces.Count == 0)
            {
                _joined = false;
                if (_index == planned.Count) return Task.FromResult<(ChannelVoiceSegment, bool)?>(null);
                var segment = planned[_index++];
                if (segment.Clip is not null) return Task.FromResult<(ChannelVoiceSegment, bool)?>((segment, false));
                foreach (var piece in Pieces(segment.Text!)) _pieces.Enqueue(piece);
            }
            var text = new StringBuilder(_pieces.Dequeue());
            while (_pieces.TryPeek(out var next) && text.Length + 1 + next.Length <= room)
                text.Append(' ').Append(_pieces.Dequeue());
            var joined = _joined;
            _joined = true;
            return Task.FromResult<(ChannelVoiceSegment, bool)?>((new(text.ToString(), null), joined));
        }
    }

    /// <summary>A complete text as speech pieces (<see cref="VoiceSpeechSegmenter"/>).</summary>
    internal static IReadOnlyList<string> Pieces(string text)
    {
        var segmenter = new VoiceSpeechSegmenter();
        var pieces = new List<VoiceSpeechSegmenter.Piece>();
        segmenter.Append(text, pieces);
        segmenter.Flush(pieces);
        return pieces.Select(piece => piece.Text).ToArray();
    }

    // A running run's reply (ChannelVoiceLiveReply): its pieces as they are written, each generated clip once its call
    // has finished and before any later text, then how the run ended.
    private sealed class LiveSource(ChannelVoiceOutboxStore store, ChannelVoiceOutboxItem item, ChannelVoiceLiveReply live)
        : ISegmentSource
    {
        private readonly HashSet<Guid> _clipsSeen = [];
        private readonly Queue<Guid> _clips = new();
        private readonly TaskCompletionSource _break = new(TaskCreationOptions.RunContinuationsAsynchronously);
        // The tool calls whose clips play here, until the run writes on.
        private string[]? _calls;
        private bool _ended;
        private bool _joined;
        // A segment was returned: a tool call reached after it is a pause of the tool's (Break).
        private bool _returned;
        private long _renewed = System.Diagnostics.Stopwatch.GetTimestamp();

        public bool MayContinue => !_ended || _clips.Count > 0 || live.TryPeek(out _);
        public string? EndNote { get; private set; }
        public bool Lost { get; private set; }
        public bool Paused { get; private set; }
        public Task Break => _break.Task;

        public async Task<(ChannelVoiceSegment Segment, bool Joined)?> NextAsync(int room, CancellationToken cancellationToken)
        {
            while (true)
            {
                if (_clips.TryDequeue(out var clip))
                {
                    _joined = false;
                    _returned = true;
                    return (new(null, clip), false);
                }
                if (live.TryPeek(out var next))
                {
                    if (next.Text is null)
                    {
                        // The calls of an earlier turn have finished by now: their last clips first.
                        if (await ReadClipsAsync(cancellationToken)) continue;
                        live.TryTake(out _);
                        _calls = next.Calls;
                        _joined = false;
                        // A call before anything was returned (the run searched before it wrote) lifts no guard: the
                        // first segment's pause would be the reply's own, not the tool's.
                        if (_returned) _break.TrySetResult();
                        await ReadClipsAsync(cancellationToken);
                        continue;
                    }
                    // Text after a tool call: every clip of the calls before it plays first.
                    if (_calls is not null)
                    {
                        var found = await ReadClipsAsync(cancellationToken);
                        _calls = null;
                        if (found) continue;
                    }
                    live.TryTake(out _);
                    var text = new StringBuilder(next.Text);
                    while (live.TryTakeText(room - text.Length - 1, out var more)) text.Append(' ').Append(more);
                    var joined = _joined;
                    _joined = true;
                    _returned = true;
                    return (new(text.ToString(), null), joined);
                }
                if (_ended) return null;
                if (live.StreamEnded)
                {
                    // The run's state is durable before its stream ends (RunWorker): still running means it paused
                    // for its provider (docs/providers.md#provider-outages).
                    var status = await store.ReadRunStatusAsync(item, cancellationToken);
                    _ended = true;
                    if (status is "queued" or "running")
                    {
                        Paused = true;
                        return null;
                    }
                    if (status == "succeeded") live.Finish();
                    else
                    {
                        live.DropTail();
                        if (status == "failed") live.Add(ChannelVoiceOutboxStore.FailureNotice);
                        else EndNote = "The run was cancelled; the rest of its reply was not spoken.";
                    }
                    continue;
                }
                // Nothing to speak yet: unfinished text waits for its sentence to end, a tool result may bring a clip.
                await live.WaitAsync(LiveRecheck, cancellationToken);
                if (live.TakeChanged()) await ReadClipsAsync(cancellationToken);
                if (System.Diagnostics.Stopwatch.GetElapsedTime(_renewed) >= LiveRecheck)
                {
                    _renewed = System.Diagnostics.Stopwatch.GetTimestamp();
                    if (!await store.RenewLeaseAsync(item, cancellationToken))
                    {
                        Lost = _ended = true;
                        return null;
                    }
                }
            }
        }

        private async Task<bool> ReadClipsAsync(CancellationToken cancellationToken)
        {
            if (_calls is null) return false;
            var found = false;
            foreach (var clip in await store.ReadRunClipsAsync(item, _calls, cancellationToken))
                if (_clipsSeen.Add(clip))
                {
                    _clips.Enqueue(clip);
                    found = true;
                }
            return found;
        }
    }

    private enum PreparedKind { Segment, End, Stopped, MediaLost, SettledElsewhere, SynthesisFailed, Paused }

    // A segment ready to play (its audio is in the owned spool), or why there is none.
    private sealed record Prepared(PreparedKind Kind, ChannelVoiceSegment Segment = default,
        CloakSpoolOwnership.Lease? Spool = null, string? Error = null, bool Joined = false, bool Continues = false,
        long SynthesisMs = 0);

    /// <summary>
    /// Incremental speech with its underrun guard (docs/channels.md#incremental-speech). Segments are prepared ahead of
    /// playback, in order, by one producer: at most one synthesized segment waits behind the one playing while the next
    /// is being synthesized. The first segment starts only when the second is synthesized, the reply has ended, or the
    /// run is at a tool call, so the reply cannot run dry right after it starts.
    /// </summary>
    private async Task DeliverPlaybackAsync(
        ChannelVoiceOutboxItem item,
        SpokenReply reply,
        ChannelVoiceLiveReply? live,
        CancellationToken cancellationToken)
    {
        reply.Incremental = live is not null;
        ISegmentSource source = live is not null ? new LiveSource(store, item, live)
            : new PlannedSource(PlanSegments(await store.ReadPlaybackAsync(item, cancellationToken)));
        // Also ends the producer when the delivery is over.
        var stop = stops?.Begin(item.AccountId) ?? new CancellationTokenSource();
        var prepared = Channel.CreateBounded<Prepared>(new BoundedChannelOptions(1) { SingleReader = true, SingleWriter = true });
        var producer = ProduceAsync(item, reply, source, prepared.Writer, stop, cancellationToken);
        try
        {
            var first = true;
            long? lastEnded = null;
            DateTime? lastSpeechEnded = null;
            // The row already says a segment may be playing (audio_ended_at NULL); true before the first segment.
            var speaking = true;
            while (true)
            {
                Prepared next;
                try { next = await prepared.Reader.ReadAsync(cancellationToken); }
                // The stop word while the delivery waits for its next segment: the producer ends without one.
                catch (Exception) when (stop.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
                { next = new(PreparedKind.Stopped); }
                switch (next.Kind)
                {
                    case PreparedKind.End:
                        // Nothing was handed to the bridge: the row is skipped, never played.
                        reply.Outcome = source.EndNote is not null ? first ? "skipped_run_cancelled" : "interrupted_run_cancelled"
                            : first ? "skipped_nothing_to_speak" : "played";
                        await store.CompleteAsync(item, first ? "skipped" : "played",
                            source.EndNote ?? (first ? "The run ended with nothing to speak." : null), cancellationToken, reply.Transcript.ToString());
                        if (reply.ChunksPlayed > 0 && source.EndNote is null) await ReportSpeechAsync(item, null);
                        return;
                    case PreparedKind.Stopped:
                        await StoppedAsync(item, reply, first, cancellationToken);
                        return;
                    case PreparedKind.SettledElsewhere:
                        reply.Outcome = "skipped_settled_elsewhere";
                        return;
                    case PreparedKind.Paused:
                        if (!first)
                        {
                            reply.Outcome = "interrupted_run_paused";
                            await store.CompleteAsync(item, "played",
                                "The run paused while its provider is unavailable; the rest of its reply was not spoken.",
                                cancellationToken, reply.Transcript.ToString());
                        }
                        // Nothing was heard: the row is given back and spoken whole when the run has ended.
                        else if (await store.ReleaseAsync(item, cancellationToken)) reply.Record = false;
                        else reply.Outcome = "skipped_settled_elsewhere";
                        return;
                    case PreparedKind.MediaLost:
                        {
                            var (status, outcome, error) = MediaLost(first);
                            reply.Outcome = outcome;
                            await store.CompleteAsync(item, status, error, cancellationToken, reply.Transcript.ToString());
                            return;
                        }
                    case PreparedKind.SynthesisFailed:
                        // The provider is missing or failed: say so where the Administrator looks, since the room only
                        // hears silence. Before the first segment nothing was heard, so the reply is skipped; after it,
                        // what was played stays played and the rest is recorded as not spoken.
                        await ReportSpeechAsync(item, next.Error);
                        reply.Outcome = first ? "skipped_synthesis_failed" : "interrupted_synthesis_failed";
                        await store.CompleteAsync(item, first ? "skipped" : "played", first
                            ? $"Text-to-speech failed before any of this reply was played: {next.Error}"
                            : $"Text-to-speech failed after {reply.ChunksPlayed + reply.ClipsPlayed} segment(s) of this reply were played; the rest was not spoken: {next.Error}",
                            cancellationToken, reply.Transcript.ToString());
                        return;
                }
                var (chunk, clip) = next.Segment;
                var spool = next.Spool!;
                var transferred = false;
                Exception? primary = null;
                try
                {
                    // The guard: the first segment waits for what follows it (a segment, or the reply's end), unless
                    // the run is at a tool call, where a pause is the tool's.
                    if (first)
                    {
                        await Task.WhenAny(prepared.Reader.WaitToReadAsync(cancellationToken).AsTask(), source.Break);
                        // The run paused for its provider meanwhile: nothing is heard, the reply is given back whole.
                        if (prepared.Reader.TryPeek(out var after) && after.Kind == PreparedKind.Paused) continue;
                    }
                    if (stop.IsCancellationRequested) { await StoppedAsync(item, reply, first, cancellationToken); return; }
                    // More of the reply may follow unless its end is already known.
                    var continues = next.Continues
                        && !(prepared.Reader.TryPeek(out var following) && following.Kind != PreparedKind.Segment);
                    using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, spool.Token);
                    // The stop word ends a segment not yet handed to the bridge: the hand-over checks this token under the
                    // bridge's command write lock, so either the play is refused or its command precedes the stop's
                    // voice_stop, which then stops it (the bridge marks a play on receipt).
                    using var playing = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, stop.Token);
                    // A delivery that no longer holds its row unmarked is discarded unplayed. The first segment waits in
                    // the bridge until the room is quiet, and so does one after a pause (a tool call); the rest follow directly.
                    var firstSegment = first;
                    var awaitQuiet = first
                        || lastEnded is { } ended && System.Diagnostics.Stopwatch.GetElapsedTime(ended) >= QuietAgainAfter;
                    // Before audio can start again, the row stops saying the agent is silent.
                    if (!speaking) { await store.MarkSpeakingAsync(item, cancellationToken); speaking = true; }
                    if (!await HandOverAsync(first, () => store.MarkFirstAudioAsync(item, lifetime.Token), async () =>
                        {
                            transferred = true;
                            var played = await cloak.PlayOwnedAudioAsync(item.AccountId, item.Target, spool, playing.Token,
                                awaitQuiet, continues, firstSegment ? item.Id : null);
                            if (chunk is not null || !reply.LastWasClip)
                            {
                                if (reply.Transcript.Length > 0) reply.Transcript.Append(' ');
                                reply.Transcript.Append(chunk ?? "[audio clip]");
                            }
                            reply.LastWasClip = chunk is null;
                            if (chunk is not null)
                            {
                                reply.ChunksPlayed++;
                                reply.Characters += chunk.Length;
                                // The pause before this part, as the bridge timed the two playbacks.
                                if (next.Joined && lastSpeechEnded is { } before && played.Timing is { } timing)
                                {
                                    var pause = Math.Max(0, (long)(timing.StartedAt - before).TotalMilliseconds);
                                    reply.PauseTotalMs += pause;
                                    reply.PauseMaxMs = Math.Max(reply.PauseMaxMs, pause);
                                    if (pause > AudiblePauseMs) reply.AudiblePauses++;
                                }
                                lastSpeechEnded = played.Timing?.EndedAt;
                            }
                            else
                            {
                                reply.ClipsPlayed++;
                                lastSpeechEnded = null;
                            }
                            if (firstSegment) reply.First = played.Timing;
                            reply.EndedAt = played.Timing?.EndedAt ?? DateTime.UtcNow;
                            // What the room has heard, and when it stopped, unless the next segment follows at once (then
                            // the row keeps saying a segment may be playing, with no write between the two).
                            speaking = prepared.Reader.TryPeek(out var queued) && queued.Kind == PreparedKind.Segment;
                            if (!speaking)
                                await store.RecordHeardAsync(item, played.Timing?.EndedAt, reply.Transcript.ToString(), cancellationToken);
                        }))
                    {
                        reply.Outcome = "skipped_settled_elsewhere";
                        return;
                    }
                    first = false;
                    lastEnded = System.Diagnostics.Stopwatch.GetTimestamp();
                }
                catch (Exception) when (stop.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
                {
                    // The bridge ends the playing segment with a failure.
                    await StoppedAsync(item, reply, first && !transferred, cancellationToken);
                    return;
                }
                catch (Exception exception) { primary = exception; throw; }
                finally
                {
                    try
                    {
                        if (!transferred)
                            spool.Finish();
                    }
                    catch (Exception cleanup) when (primary is not null)
                    { throw new AggregateException("Voice playback and owned audio cleanup failed.", primary, cleanup); }
                }
            }
        }
        finally
        {
            // Segments prepared ahead and never played: their audio is released, whatever ended the delivery.
            stop.Cancel();
            try { await producer; }
            catch (Exception exception)
            {
                if (logger.IsEnabled(LogLevel.Debug))
                    logger.LogDebug(exception, "The segment producer of voice delivery {DeliveryId} ended with its delivery", item.Id);
            }
            while (prepared.Reader.TryRead(out var unplayed)) unplayed.Spool?.Finish();
            if (stops is not null) stops.End(item.AccountId, stop);
            else stop.Dispose();
        }
    }

    // Prepares the reply's segments in order, ahead of playback, until one ends the reply. A failure reaches the delivery
    // through the channel.
    private async Task ProduceAsync(ChannelVoiceOutboxItem item, SpokenReply reply, ISegmentSource source,
        ChannelWriter<Prepared> prepared, CancellationTokenSource stop, CancellationToken cancellationToken)
    {
        try
        {
            using var writing = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, stop.Token);
            // 0: the first segment is one piece, so the reply starts as early as the guard allows.
            var room = 0;
            double slowest = 0;
            while (true)
            {
                var next = await PrepareAsync(item, reply, source, room, stop, cancellationToken);
                if (next.Kind == PreparedKind.Segment)
                {
                    var characters = next.Segment.Text?.Length ?? 0;
                    if (characters > 0) slowest = Math.Max(slowest, (double)next.SynthesisMs / characters);
                    room = characters == 0 ? MaximumSegmentCharacters
                        : SegmentRoom(WaveDurationMs(next.Spool!.Path) ?? characters * AssumedAudioMsPerCharacter, slowest);
                }
                try { await prepared.WriteAsync(next, writing.Token); }
                catch (OperationCanceledException)
                {
                    next.Spool?.Finish();
                    break;
                }
                if (next.Kind != PreparedKind.Segment) break;
            }
            prepared.TryComplete();
        }
        catch (Exception exception) { prepared.TryComplete(exception); }
    }

    /// <summary>
    /// The most characters the segment after one of <paramref name="audioMs"/> may group: those whose synthesis, at
    /// <paramref name="slowestMsPerCharacter"/> (the slowest rate this reply has measured, whole requests per character;
    /// 0 before the first measurement), takes <see cref="SegmentSynthesisShare"/> of that audio, at most
    /// <see cref="MaximumSegmentCharacters"/>. A segment always takes at least its first piece.
    /// </summary>
    internal static int SegmentRoom(double audioMs, double slowestMsPerCharacter) => (int)Math.Min(MaximumSegmentCharacters,
        SegmentSynthesisShare * audioMs / (slowestMsPerCharacter > 0 ? slowestMsPerCharacter : AssumedSynthesisMsPerCharacter));

    /// <summary>The audio length of a RIFF/WAVE file from its header, or null when it is not one.</summary>
    internal static double? WaveDurationMs(string path)
    {
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            Span<byte> header = stackalloc byte[4_096];
            var read = file.ReadAtLeast(header, header.Length, throwOnEndOfStream: false);
            header = header[..read];
            if (read < 12 || !header[..4].SequenceEqual("RIFF"u8) || !header.Slice(8, 4).SequenceEqual("WAVE"u8)) return null;
            uint byteRate = 0;
            for (var offset = 12; offset + 8 <= read;)
            {
                var size = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(header.Slice(offset + 4, 4));
                if (header.Slice(offset, 4).SequenceEqual("fmt "u8) && offset + 20 <= read)
                    byteRate = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(header.Slice(offset + 16, 4));
                else if (header.Slice(offset, 4).SequenceEqual("data"u8))
                {
                    if (byteRate == 0) return null;
                    // A streamed WAV may not know its size: the rest of the file is the audio.
                    var bytes = Math.Min(size, Math.Max(0, file.Length - offset - 8));
                    return bytes * 1000.0 / byteRate;
                }
                if (size > int.MaxValue - offset - 9) return null;
                offset += 8 + (int)size + (int)(size & 1);
            }
            return null;
        }
        catch (IOException) { return null; }
    }

    // The next segment with its audio written to an owned spool. Anything but a Segment owns no spool.
    private async Task<Prepared> PrepareAsync(ChannelVoiceOutboxItem item, SpokenReply reply, ISegmentSource source, int room,
        CancellationTokenSource stop, CancellationToken cancellationToken)
    {
        while (true)
        {
            ChannelVoiceSegment segment;
            bool joined, continues;
            try
            {
                using var waiting = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, stop.Token);
                if (await source.NextAsync(room, waiting.Token) is not { } next)
                    return new(source.Lost ? PreparedKind.SettledElsewhere : source.Paused ? PreparedKind.Paused : PreparedKind.End);
                (segment, joined) = next;
                continues = source.MayContinue;
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                return new(PreparedKind.Stopped);
            }
            var (chunk, clip) = segment;
            var path = Path.Combine(settings.MediaRootPath, item.AccountId.ToString("N"), $"{Guid.NewGuid():N}.audio");
            var spool = await cloak.ReserveOwnedAudioAsync(item.AccountId, path, cancellationToken);
            if (chunk is not null) reply.Chunks++;
            else reply.Clips++;
            if (spool is null) return new(PreparedKind.MediaLost);
            var ready = false;
            Exception? primary = null;
            try
            {
                using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, spool.Token);
                // The stop word ends a segment being prepared.
                using var preparation = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, stop.Token);
                var session = await cloak.ReadPlaybackSessionAsync(item.AccountId, lifetime.Token);
                if (session.Status != "connected" || !session.CanSpeak
                    || session.ScopeId != item.Target.ScopeId || session.ConversationId != item.Target.ConversationId)
                    return new(PreparedKind.MediaLost);
                long synthesisMs = 0;
                if (chunk is not null)
                {
                    var synthesisStarted = System.Diagnostics.Stopwatch.GetTimestamp();
                    try
                    {
                        async Task<VoiceSynthesisDecision?> SelectVoiceAsync(VoiceSynthesisControls controls, CancellationToken token)
                        {
                            if (!reply.ExpressionDecided)
                            {
                                var started = System.Diagnostics.Stopwatch.GetTimestamp();
                                reply.VoiceDecision = await expressions!.SelectAsync(item, chunk, token, controls);
                                reply.ExpressionMs = (long)System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                                reply.ExpressionDecided = true;
                            }
                            return reply.VoiceDecision;
                        }

                        var previousExpressionMs = reply.ExpressionMs ?? 0;
                        await WriteOwnedAudioAsync(spool, async (destination, token) =>
                        {
                            var audio = await speech.SynthesizeAsync(item.OwnerUserId, new(chunk, ContextId: item.Id.ToString("N")),
                                destination, token, expressions?.Enabled == true ? SelectVoiceAsync : null);
                            if (audio.OutputGainAcknowledged is false) reply.UnacknowledgedGainChunks++;
                        }, preparation.Token);
                        // The once-per-reply decision must not distort the later chunk-size predictor.
                        synthesisMs -= (reply.ExpressionMs ?? 0) - previousExpressionMs;
                    }
                    catch (Exception exception) when (exception is not OperationCanceledException && !preparation.IsCancellationRequested)
                    {
                        return new(PreparedKind.SynthesisFailed, Error: exception.Message);
                    }
                    synthesisMs += (long)System.Diagnostics.Stopwatch.GetElapsedTime(synthesisStarted).TotalMilliseconds;
                    reply.SynthesisMs += synthesisMs;
                }
                else
                {
                    // A clip can run for minutes: each one renews the claim, so recovery and route settlement never
                    // take a delivery that is still playing (the claim lease covers one reply, not six long tracks).
                    if (!await store.RenewLeaseAsync(item, lifetime.Token)) return new(PreparedKind.SettledElsewhere);
                    var content = await store.ReadClipAsync(item, clip!.Value, preparation.Token);
                    if (content is null) continue; // Deleted with its message.
                    await WriteOwnedAudioAsync(spool, (destination, token) => destination.WriteAsync(content, token).AsTask(),
                        preparation.Token);
                }
                ready = true;
                return new(PreparedKind.Segment, segment, spool, Joined: joined, Continues: continues, SynthesisMs: synthesisMs);
            }
            catch (Exception) when (stop.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                return new(PreparedKind.Stopped);
            }
            catch (Exception exception) { primary = exception; throw; }
            finally
            {
                try
                {
                    if (!ready) spool.Finish();
                }
                catch (Exception cleanup) when (primary is not null)
                { throw new AggregateException("Voice synthesis and owned audio cleanup failed.", primary, cleanup); }
            }
        }
    }

    // Presentation only: a warning that cannot be recorded never changes the delivery.
    private async Task ReportSpeechAsync(ChannelVoiceOutboxItem item, string? failure)
    {
        try { await cloak.ReportVoiceSpeechAsync(item.AccountId, failure); }
        catch (Exception exception)
        {
            if (logger.IsEnabled(LogLevel.Warning))
                logger.LogWarning(exception, "The voice speech warning of account {AccountId} could not be recorded", item.AccountId);
        }
    }

    // The stop word ended this reply: what was heard stays played, a reply that never started is skipped.
    // Whatever the run still writes is not spoken either (the live reply is closed with its delivery).
    private async Task StoppedAsync(ChannelVoiceOutboxItem item, SpokenReply reply, bool nothingPlayed,
        CancellationToken cancellationToken)
    {
        reply.Outcome = "stopped";
        await store.CompleteAsync(item, nothingPlayed ? "skipped" : "played",
            "Stopped by the voice stop word; the rest of this reply was not played.", cancellationToken, reply.Transcript.ToString());
    }

    /// <summary>
    /// How a delivery ends when the bot is not media-ready in its voice channel. Before the first chunk
    /// nothing was heard and the reply is skipped; after it, some of it was (the first-audio marker is set,
    /// and a marked delivery is never <c>skipped</c>), so it ends <c>indeterminate</c>.
    /// </summary>
    internal static (string Status, string Outcome, string Error) MediaLost(bool firstChunk) => firstChunk
        ? ("skipped", "skipped_not_media_ready",
            "The bot was not media-ready in the source voice channel when the response completed.")
        : ("indeterminate", "interrupted_not_media_ready",
            "The bot stopped being media-ready in the source voice channel while the response was playing; only its start was played.");

    /// <summary>
    /// Hands one synthesized chunk to the bridge. Before the first chunk the first-audio marker is set by
    /// compare-and-set (<see cref="ChannelVoiceOutboxStore.MarkFirstAudioAsync"/>); when that fails, the
    /// delivery was settled elsewhere, and nothing is played (false).
    /// </summary>
    internal static async Task<bool> HandOverAsync(bool firstChunk, Func<Task<bool>> markFirstAudio, Func<Task> play)
    {
        if (firstChunk && !await markFirstAudio()) return false;
        await play();
        return true;
    }

    // Caller already owns the account lease; it retains ownership across both
    // this stream's actual close and subsequent native handoff/cleanup.
    internal static async Task WriteOwnedAudioAsync(CloakSpoolOwnership.Lease spool,
        Func<Stream, CancellationToken, Task> synthesize, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        spool.Token.ThrowIfCancellationRequested();
        Directory.CreateDirectory(Path.GetDirectoryName(spool.Path)!);
        await using var destination = new FileStream(spool.Path, FileMode.CreateNew,
            FileAccess.Write, FileShare.None, 81_920,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        await synthesize(destination, cancellationToken);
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

    /// <summary>
    /// The segments as spoken chunks and clips. All texts share the spoken budget: the text that would pass it is shortened
    /// with the notice, and nothing after it plays, so the notice is the last thing heard.
    /// </summary>
    internal static IReadOnlyList<ChannelVoiceSegment> PlanSegments(IReadOnlyList<ChannelVoiceSegment> playback)
    {
        var planned = new List<ChannelVoiceSegment>();
        var remaining = MaxSpokenResponseCharacters;
        foreach (var segment in playback)
        {
            if (segment.Clip is not null) { planned.Add(segment); continue; }
            if (string.IsNullOrWhiteSpace(segment.Text)) continue;
            planned.AddRange(SpeechChunks(SpokenContent(segment.Text, remaining)).Select(chunk => new ChannelVoiceSegment(chunk, null)));
            if (segment.Text.Length > remaining) break;
            remaining -= segment.Text.Length;
        }
        return planned;
    }

    internal static string SpokenContent(string content, int limit = MaxSpokenResponseCharacters)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(content);
        if (content.Length <= limit) return content;
        var prefixLength = limit - TruncationNotice.Length;
        if (prefixLength <= 0) return TruncationNotice.Trim();
        if (char.IsHighSurrogate(content[prefixLength - 1])
            && char.IsLowSurrogate(content[prefixLength])) prefixLength--;
        return content[..prefixLength].TrimEnd() + TruncationNotice;
    }
}
