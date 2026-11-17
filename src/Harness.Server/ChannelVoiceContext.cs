internal sealed record ChannelVoiceContextToken(
    long RuntimeRevision, Guid SessionId, long Sequence, string NativeUserId, Guid ParticipantId,
    ChannelVoiceSessionLifetime Lifetime);

internal sealed record ChannelVoiceTranscript(
    string EventKey, string NativeMessageId, string NativeUserId, string? NativeUserDisplayName,
    string Text, DateTime StartedAt, DateTime EndedAt, DateTime TranscribedAt, long Sequence,
    string TimingSource = "receiver");

internal sealed record ChannelVoiceContextParticipant(
    string NativeUserId, string? DisplayName, bool Connected, DateTime FirstSeenAt,
    DateTime LastSeenAt, DateTime? LeftAt, ChannelVoiceParticipant VoiceState,
    IReadOnlyList<ChannelVoiceTranscript> Transcripts);

/// <summary>The binding route a room's live speech was captured for: only that route reads it back (spec 11.2).</summary>
internal sealed record ChannelVoiceContextRoute(Guid BindingId, long Generation);

/// <summary>
/// One speaker's retained utterance audio (docs/channels.md#live-voice-context): 16-bit PCM pieces, oldest first, all in
/// one format. Null <see cref="Pcm"/> with the names of the speakers whose audio is retained when the name matched none.
/// </summary>
internal sealed record ChannelVoiceSpeechAudio(string? Name, int SampleRate, int Channels, IReadOnlyList<byte[]>? Pcm,
    IReadOnlyList<string> Speakers, bool Ambiguous = false);

internal sealed record ChannelVoiceContextSnapshot(
    Guid SessionId, string ScopeId, string ConversationId, DateTime JoinedAt,
    DateTime ObservedAt, IReadOnlyList<ChannelVoiceContextParticipant> Participants,
    IReadOnlyList<ChannelVoiceTranscript> Transcripts, long EvictedTranscripts,
    long RejectedTranscripts,
    int TranscriptRetentionMinutes, int DepartedParticipantRetentionMinutes);

// Live, process-local state. A native account owns at most one context; immutable
// snapshots never expose mutable collections to API readers or STT consumers. The bot's
// session is the connection's, but its speech history is private to the binding route it
// was transcribed for: a reader or writer of another route (another owner's binding of the
// same room, or the same binding after it was closed or re-addressed) starts from empty.
internal sealed class ChannelVoiceContextStore : IDisposable
{
    private readonly object _gate = new();
    private readonly Dictionary<Guid, Context> _accounts = [];
    private bool _disposed;
    private readonly TimeProvider _clock;
    private readonly int _transcriptMinutes;
    private readonly int _departedMinutes;
    private readonly long _transcriptTicks;
    private readonly long _departedTicks;
    private readonly int _maxTranscripts;
    private readonly int _maxCharacters;
    private readonly int _maxParticipants;
    private const int MaxAccounts = 16; // Same bound as managed native accounts.
    // Each speaker's utterance audio is kept in memory for generate_audio's speech sources (owner decision, r46): five
    // minutes from the end of each utterance, never written anywhere, dropped when the speaker leaves the room, when
    // the room's route or session changes, and on restart. A room keeps at most 64 MiB (about 35 minutes of the
    // bridge's 16 kHz mono speech); past that its oldest audio goes first.
    internal static readonly TimeSpan SpeechAudioRetention = TimeSpan.FromMinutes(5);
    internal const long MaxSpeechAudioBytesPerRoom = 64L * 1024 * 1024;
    // The bridge's utterances are at most 60 s of 16 kHz mono 16-bit PCM (about 1.9 MB); a larger file is not kept.
    internal const int MaxSpeechAudioFileBytes = 8 * 1024 * 1024;
    private static readonly IComparer<ChannelVoiceTranscript> TranscriptOrder =
        Comparer<ChannelVoiceTranscript>.Create(Compare);

    public ChannelVoiceContextStore(IConfiguration configuration) : this(configuration, TimeProvider.System) { }

    internal ChannelVoiceContextStore(IConfiguration configuration, TimeProvider clock)
    {
        _clock = clock;
        _transcriptMinutes = Setting(configuration, "TranscriptRetentionMinutes", 30, 1, 1_440);
        _departedMinutes = Setting(configuration, "DepartedParticipantRetentionMinutes", 10, 0, 1_440);
        _transcriptTicks = _transcriptMinutes * TimeSpan.TicksPerMinute;
        _departedTicks = _departedMinutes * TimeSpan.TicksPerMinute;
        _maxTranscripts = Setting(configuration, "MaxTranscriptsPerChannel", 2_000, 1, 100_000);
        _maxCharacters = Setting(configuration, "MaxTranscriptCharactersPerChannel", 1_000_000, 1, 10_000_000);
        _maxParticipants = Setting(configuration, "MaxRetainedParticipants", 10_000, 1, ChannelVoiceContract.MaxParticipants);
        Presence = new(clock);
        _speechExpiry = clock.CreateTimer(_ => ExpireSpeechAudio(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    // Speech audio leaves memory when its five minutes end even in a room where nothing else happens (no utterance,
    // roster change or read would prune it): this timer is armed for the earliest retained utterance's expiry.
    private readonly ITimer _speechExpiry;

    private void ExpireSpeechAudio()
    {
        lock (_gate)
        {
            if (_disposed) return;
            var now = _clock.GetUtcNow().UtcDateTime;
            foreach (var context in _accounts.Values) Prune(context, now);
            ArmSpeechExpiry(now);
        }
    }

    // Under _gate: the timer fires at the earliest retained utterance's expiry, or never when none is held.
    private void ArmSpeechExpiry(DateTime now)
    {
        var earliest = long.MaxValue;
        foreach (var context in _accounts.Values)
            if (context.SpeechBytes > 0)
                foreach (var participant in context.Participants.Values)
                    if (participant.Speech.Count > 0)
                        earliest = Math.Min(earliest, participant.Speech[0].EndedAt.Ticks + SpeechAudioRetention.Ticks);
        _speechExpiry.Change(earliest == long.MaxValue ? Timeout.InfiniteTimeSpan
            : TimeSpan.FromTicks(Math.Max(0, earliest - now.Ticks)), Timeout.InfiniteTimeSpan);
    }

    /// <summary>The rooms' presence over time, from the rosters this store accepts (Audience's roster: ChannelAddresseeShadow).</summary>
    internal ChannelVoicePresenceTimeline Presence { get; }

    private static int Setting(IConfiguration configuration, string name, int fallback, int minimum, int maximum)
    {
        var raw = configuration[$"Channels:VoiceContext:{name}"];
        if (raw is null) return fallback;
        if (!int.TryParse(raw, System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out var value)
            || value < minimum || value > maximum)
            throw new InvalidOperationException($"Channels:VoiceContext:{name} must be between {minimum} and {maximum}.");
        return value;
    }

    // The native boundary validates and owns this immutable session projection
    // with ChannelVoiceContract before admission. Roster records are copied
    // into our state below; no caller-owned participant list is consulted later.
    internal void Observe(ChannelAccountContext account, long revision, Guid? sessionId, ChannelVoiceSession session)
    {
        Context? retired = null;
        Context? rejected = null;
        Exception? primary = null;
        try
        {
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (_accounts.TryGetValue(account.Id, out var prior) && revision < prior.Revision) return;
                if (session.Status != "connected" || !session.CanListen || sessionId is null || sessionId == Guid.Empty)
                {
                    _accounts.Remove(account.Id, out retired);
                    Presence.Lose(account.Id);
                    return;
                }
                var now = _clock.GetUtcNow().UtcDateTime;
                var fresh = prior is null || prior.Account.StateNamespace != account.StateNamespace
                    || prior.Revision != revision || prior.SessionId != sessionId
                    || prior.Session.ScopeId != session.ScopeId || prior.Session.ConversationId != session.ConversationId;
                var context = fresh ? new Context(account, revision, sessionId.Value, session, now) : prior!;
                Prune(context, now);
                var participants = session.Participants!;
                var present = participants.Select(p => p.NativeUserId).ToHashSet(StringComparer.Ordinal);
                // Prune has already removed expired departures. A zero window also
                // retires newly absent users before they consume the new roster's capacity.
                var retainedCount = present.Count;
                if (_departedMinutes > 0)
                    retainedCount += context.Participants.Keys.Count(id => !present.Contains(id));
                if (retainedCount > _maxParticipants || fresh && !_accounts.ContainsKey(account.Id) && _accounts.Count >= MaxAccounts)
                {
                    _accounts.Remove(account.Id, out retired);
                    Presence.Lose(account.Id);
                    if (fresh) rejected = context;
                    throw new ChannelProtocolException("Voice live context participant/account capacity exceeded; context was retired.");
                }
                foreach (var participant in context.Participants.Values)
                    if (!present.Contains(participant.State.NativeUserId) && participant.LeftAt is null)
                    {
                        participant.LeftAt = now;
                        ForgetSpeechAudio(context, participant);
                        context.NextExpiryTicks = Math.Min(context.NextExpiryTicks, now.Ticks + _departedTicks);
                    }
                foreach (var participant in participants)
                {
                    if (!context.Participants.TryGetValue(participant.NativeUserId, out var state))
                        context.Participants.Add(participant.NativeUserId, state = new(participant, now));
                    state.State = participant;
                    state.LastSeenAt = now;
                    state.LeftAt = null;
                }
                context.Session = session;
                context.ObservedAt = now;
                Prune(context, now);
                _accounts[account.Id] = context;
                Presence.Observe(new(account.Id, account.StateNamespace, session.ScopeId!, session.ConversationId!), present);
                if (fresh) retired = prior;
            }
        }
        catch (Exception exception) { primary = exception; throw; }
        finally
        {
            try { RetireContexts(retired, rejected); }
            catch (Exception cleanup) when (primary is not null)
            { throw new AggregateException("Voice context update and session retirement both failed.", primary, cleanup); }
        }
    }

    internal bool TryCapture(ChannelAccountContext account, CloakVoiceUtterance utterance, out ChannelVoiceContextToken? token)
    {
        lock (_gate)
        {
            token = null;
            if (!TryFind(account, utterance.ScopeId, utterance.ConversationId, out var context)
                || context.SessionId != utterance.SessionId
                || !context.Participants.ContainsKey(utterance.NativeUserId)) return false;
            Prune(context, _clock.GetUtcNow().UtcDateTime);
            if (!context.Participants.TryGetValue(utterance.NativeUserId, out var participant)) return false;
            token = new(context.Revision, context.SessionId, checked(++context.Sequence),
                utterance.NativeUserId, participant.Id, context.Lifetime);
            return true;
        }
    }

    // History retention cannot revoke an already captured allowed user's turn.
    // The worker still requires the original listening session and current ACL.
    internal bool IsSessionCurrent(ChannelAccountContext account, ChannelVoiceContextToken token)
    {
        lock (_gate)
            return _accounts.TryGetValue(account.Id, out var context)
                && context.Account.StateNamespace == account.StateNamespace
                && Matches(context, token);
    }

    internal ChannelVoiceSessionRegistration? RegisterSessionCancellation(ChannelAccountContext account,
        ChannelVoiceContextToken token, CancellationTokenSource request)
    {
        lock (_gate)
            if (_accounts.TryGetValue(account.Id, out var context)
                && context.Account.StateNamespace == account.StateNamespace && Matches(context, token))
                return context.Lifetime.Register(request);
        request.Cancel();
        return null;
    }

    internal bool TryAcceptSession(ChannelAccountContext account, ChannelVoiceContextToken token,
        ChannelVoiceSessionRegistration? registration)
    {
        lock (_gate)
        {
            if (registration is null || !_accounts.TryGetValue(account.Id, out var context)
                || context.Account.StateNamespace != account.StateNamespace || !Matches(context, token)
                || !registration.BelongsTo(context.Lifetime)) return false;
            // This is the acceptance boundary for the original route. Future
            // room changes cannot cancel its already accepted durable input.
            registration.Accept();
            return true;
        }
    }

    private static bool Matches(Context context, ChannelVoiceContextToken token) =>
        context.Revision == token.RuntimeRevision && context.SessionId == token.SessionId
        && ReferenceEquals(context.Lifetime, token.Lifetime);

    // The ingress worker supplies immutable text already validated by
    // ProviderSpeechContract. This store owns retention and session admission.
    // wave: the utterance's WAV as the bridge wrote it, kept as the speaker's recent audio when it is the bridge's
    // canonical 16-bit PCM WAV (null keeps none).
    internal bool Append(ChannelAccountContext account, ChannelVoiceContextToken token,
        CloakVoiceUtterance utterance, string text, ChannelVoiceContextRoute route, byte[]? wave = null)
    {
        lock (_gate)
        {
            if (!TryFind(account, utterance.ScopeId, utterance.ConversationId, out var context)
                || !Matches(context, token)) return false;
            if (context.Route != route) Rebind(context, route);
            var now = _clock.GetUtcNow().UtcDateTime;
            Prune(context, now);
            if (utterance.NativeUserId != token.NativeUserId
                || !context.Participants.TryGetValue(utterance.NativeUserId, out var participant)
                || participant.Id != token.ParticipantId
                || context.Events.Contains(utterance.EventKey)) return false;
            if (text.Length > _maxCharacters)
            {
                context.Rejected++;
                return false;
            }
            var end = utterance.EndedAt ?? utterance.OccurredAt ?? now;
            var start = utterance.StartedAt ?? end;
            var expiryTicks = end.Ticks + _transcriptTicks;
            if (expiryTicks <= now.Ticks) return false;
            participant.DisplayName = utterance.NativeUserDisplayName ?? participant.DisplayName;
            var transcript = new ChannelVoiceTranscript(utterance.EventKey, utterance.NativeMessageId, utterance.NativeUserId,
                utterance.NativeUserDisplayName, text, start, end, now, token.Sequence);
            var history = context.Transcripts;
            // Most completions extend chronology. Late STT inserts into the
            // same (start, captured sequence) order without sorting old entries.
            if (history.Count == 0 || Compare(history[^1], transcript) <= 0)
                history.Add(transcript);
            else
            {
                var index = history.BinarySearch(transcript, TranscriptOrder);
                history.Insert(index < 0 ? ~index : index, transcript);
            }
            context.Events.Add(utterance.EventKey);
            context.Characters += text.Length;
            context.NextExpiryTicks = Math.Min(context.NextExpiryTicks, expiryTicks);
            // Completion can arrive out of order. Retention evicts speech chronology,
            // never an arbitrary participant's history or the latest STT completion.
            var removeCount = 0;
            while (history.Count - removeCount > _maxTranscripts || context.Characters > _maxCharacters)
                ForgetTranscript(context, history[removeCount++]);
            if (removeCount > 0) history.RemoveRange(0, removeCount);
            // A speaker who has left keeps no audio, even from an utterance transcribed after they left.
            if (wave is not null && participant.LeftAt is null && TryReadPcm(wave, out var sampleRate, out var channels, out var pcm)
                && end.Ticks + SpeechAudioRetention.Ticks > now.Ticks)
            {
                var speech = participant.Speech;
                var audio = new SpeechAudio(pcm, sampleRate, channels, end);
                var index = speech.FindLastIndex(item => item.EndedAt <= end) + 1;
                speech.Insert(index, audio);
                context.SpeechBytes += pcm.Length;
                context.NextExpiryTicks = Math.Min(context.NextExpiryTicks, end.Ticks + SpeechAudioRetention.Ticks);
                while (context.SpeechBytes > MaxSpeechAudioBytesPerRoom)
                {
                    var oldest = context.Participants.Values.Where(item => item.Speech.Count > 0)
                        .MinBy(item => item.Speech[0].EndedAt)!;
                    context.SpeechBytes -= oldest.Speech[0].Pcm.Length;
                    oldest.Speech.RemoveAt(0);
                }
                ArmSpeechExpiry(now);
            }
            return true;
        }
    }

    /// <summary>
    /// The retained utterance audio of the connected speaker whose visible name is <paramref name="name"/> (as the
    /// [user: NAME] prefix shows it, case ignored), for the route it was captured for; another route reads none.
    /// </summary>
    internal ChannelVoiceSpeechAudio? ReadSpeechAudio(Guid accountId, Guid stateNamespace, ChannelVoiceTarget target,
        ChannelVoiceContextRoute route, string name)
    {
        lock (_gate)
        {
            if (!_accounts.TryGetValue(accountId, out var context) || context.Account.StateNamespace != stateNamespace
                || context.Session.ScopeId != target.ScopeId || context.Session.ConversationId != target.ConversationId)
                return null;
            Prune(context, _clock.GetUtcNow().UtcDateTime);
            if (context.Route != route) return new(null, 0, 0, null, []);
            var speaking = context.Participants.Values
                .Where(item => item.LeftAt is null && item.Speech.Count > 0 && ChannelSenderLabel.Sanitize(item.DisplayName) is not null)
                .ToArray();
            var wanted = ChannelSenderLabel.Sanitize(name);
            var matches = speaking.Where(item => string.Equals(ChannelSenderLabel.Sanitize(item.DisplayName), wanted,
                StringComparison.OrdinalIgnoreCase)).ToArray();
            var speakers = speaking.Select(item => ChannelSenderLabel.Sanitize(item.DisplayName)!)
                .Order(StringComparer.OrdinalIgnoreCase).ToArray();
            if (matches.Length != 1) return new(null, 0, 0, null, speakers, Ambiguous: matches.Length > 1);
            var newest = matches[0].Speech[^1];
            return new(ChannelSenderLabel.Sanitize(matches[0].DisplayName), newest.SampleRate, newest.Channels,
                matches[0].Speech.Where(item => item.SampleRate == newest.SampleRate && item.Channels == newest.Channels)
                    .Select(item => item.Pcm).ToArray(), speakers);
        }
    }

    // The bridge's canonical utterance WAV (pcm16Wave): a 44-byte header, then 16-bit PCM, 1–2 channels at 8–192 kHz.
    internal static bool TryReadPcm(byte[] wave, out int sampleRate, out int channels, out byte[] pcm)
    {
        sampleRate = channels = 0;
        pcm = [];
        var span = wave.AsSpan();
        if (span.Length <= 44 || span.Length > MaxSpeechAudioFileBytes || !span.StartsWith("RIFF"u8)
            || !span[8..16].SequenceEqual("WAVEfmt "u8) || !span[36..40].SequenceEqual("data"u8)) return false;
        var formatLength = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(span[16..]);
        var format = System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(span[20..]);
        channels = System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(span[22..]);
        sampleRate = (int)Math.Min(int.MaxValue, System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(span[24..]));
        var bits = System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(span[34..]);
        var length = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(span[40..]);
        if (formatLength != 16 || format != 1 || bits != 16 || channels is < 1 or > 2 || sampleRate is < 8_000 or > 192_000
            || length != span.Length - 44 || length % (2 * channels) != 0) return false;
        pcm = span[44..].ToArray();
        return true;
    }

    // Another route's reader sees the room's live roster, never the speech, names or counts captured for a route
    // that is not its own.
    internal ChannelVoiceContextSnapshot? Read(ChannelAccountContext account, ChannelVoiceTarget target, ChannelVoiceContextRoute route)
    {
        lock (_gate)
        {
            if (!TryFind(account, target.ScopeId, target.ConversationId, out var context)) return null;
            Prune(context, _clock.GetUtcNow().UtcDateTime);
            var own = context.Route == route;
            var transcripts = own ? context.Transcripts.ToArray() : [];
            var byUser = transcripts.ToLookup(t => t.NativeUserId, StringComparer.Ordinal);
            return new(context.SessionId, target.ScopeId, target.ConversationId, context.Session.JoinedAt!.Value,
                context.ObservedAt, context.Participants.Values.OrderBy(p => p.State.NativeUserId, StringComparer.Ordinal)
                    .Select(p => new ChannelVoiceContextParticipant(p.State.NativeUserId, own ? p.DisplayName : null, p.LeftAt is null,
                        p.FirstSeenAt, p.LastSeenAt, p.LeftAt, p.State, byUser[p.State.NativeUserId].ToArray())).ToArray(),
                transcripts, own ? context.Evicted : 0, own ? context.Rejected : 0, _transcriptMinutes, _departedMinutes);
        }
    }

    internal ChannelVoiceParticipantsSnapshot? ReadParticipants(ChannelAccountContext account, ChannelVoiceTarget target,
        ChannelVoiceContextRoute route)
    {
        lock (_gate)
        {
            if (!TryFind(account, target.ScopeId, target.ConversationId, out var context)) return null;
            var own = context.Route == route;
            // Current session membership is already validated/copied by Observe.
            // Project just the connected roster; no transcript scan/copy is needed.
            var participants = context.Session.Participants!
                .OrderBy(p => p.NativeUserId, StringComparer.Ordinal)
                .Select(p => new ChannelVoiceCurrentParticipant(p.NativeUserId,
                    own ? context.Participants[p.NativeUserId].DisplayName : null, p.Muted, p.Deafened,
                    p.ServerMuted, p.ServerDeafened, p.Reconnecting)).ToArray();
            return new(context.SessionId, target.ScopeId, target.ConversationId,
                context.Session.JoinedAt!.Value, context.ObservedAt, participants);
        }
    }

    internal void RemoveAccount(Guid accountId, long? runtimeRevision = null)
    {
        Context? retired = null;
        lock (_gate)
            if (_accounts.TryGetValue(accountId, out var context)
                && (runtimeRevision is null || context.Revision == runtimeRevision))
            {
                _accounts.Remove(accountId, out retired);
                Presence.Lose(accountId);
            }
        retired?.Lifetime.Retire();
    }

    internal void RemoveScope(Guid accountId, string scopeId, long? runtimeRevision = null)
    {
        Context? retired = null;
        lock (_gate)
            if (_accounts.TryGetValue(accountId, out var context) && context.Session.ScopeId == scopeId
                && (runtimeRevision is null || context.Revision == runtimeRevision))
            {
                _accounts.Remove(accountId, out retired);
                Presence.Lose(accountId);
            }
        retired?.Lifetime.Retire();
    }

    internal void RetainTargets(Guid accountId, IReadOnlyList<CloakVoiceTargetConfiguration> targets)
    {
        Context? retired = null;
        lock (_gate)
        {
            if (!_accounts.TryGetValue(accountId, out var context)) return;
            if (!targets.Any(t => t.ScopeId == context.Session.ScopeId && t.ConversationId == context.Session.ConversationId))
            {
                _accounts.Remove(accountId, out retired);
                Presence.Lose(accountId);
            }
            else
                Prune(context, _clock.GetUtcNow().UtcDateTime);
        }
        retired?.Lifetime.Retire();
    }

    public void Dispose()
    {
        Context[] retired;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _speechExpiry.Dispose();
            retired = _accounts.Values.ToArray();
            _accounts.Clear();
        }
        var failures = new List<Exception>();
        foreach (var context in retired)
            try { context.Lifetime.Retire(); }
            catch (Exception exception) { failures.Add(exception); }
        if (failures.Count > 0) throw new AggregateException("Voice session cancellation failed during context disposal.", failures);
    }

    private static void RetireContexts(Context? first, Context? second)
    {
        Exception? firstFailure = null;
        try { first?.Lifetime.Retire(); }
        catch (Exception exception) { firstFailure = exception; }
        try { if (!ReferenceEquals(first, second)) second?.Lifetime.Retire(); }
        catch (Exception exception)
        {
            if (firstFailure is not null)
                throw new AggregateException("Both voice context lifetimes failed to retire.", firstFailure, exception);
            throw;
        }
        if (firstFailure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(firstFailure).Throw();
    }

    private bool TryFind(ChannelAccountContext account, string scopeId, string channelId, out Context context)
    {
        if (_accounts.TryGetValue(account.Id, out context!) && context.Account.StateNamespace == account.StateNamespace
            && context.Session.ScopeId == scopeId && context.Session.ConversationId == channelId) return true;
        context = null!;
        return false;
    }

    private void Prune(Context context, DateTime now)
    {
        var nowTicks = now.Ticks;
        if (nowTicks < context.NextExpiryTicks) return;
        var nextExpiryTicks = long.MaxValue;
        List<string>? expiredParticipants = null;
        foreach (var (id, participant) in context.Participants)
        {
            if (participant.LeftAt is not { } left) continue;
            var expiryTicks = left.Ticks + _departedTicks;
            if (expiryTicks <= nowTicks)
                (expiredParticipants ??= []).Add(id);
            else
                nextExpiryTicks = Math.Min(nextExpiryTicks, expiryTicks);
        }
        if (expiredParticipants is not null)
            foreach (var id in expiredParticipants)
            {
                ForgetSpeechAudio(context, context.Participants[id]);
                context.Participants.Remove(id);
            }
        foreach (var participant in context.Participants.Values)
        {
            var speech = participant.Speech;
            var expired = 0;
            while (expired < speech.Count && speech[expired].EndedAt.Ticks + SpeechAudioRetention.Ticks <= nowTicks)
                context.SpeechBytes -= speech[expired++].Pcm.Length;
            if (expired > 0) speech.RemoveRange(0, expired);
            if (speech.Count > 0) nextExpiryTicks = Math.Min(nextExpiryTicks, speech[0].EndedAt.Ticks + SpeechAudioRetention.Ticks);
        }

        // Start order does not imply end order for overlapping speech. Inspect
        // all entries only when an expiry is due, and compact survivors once.
        var history = context.Transcripts;
        var kept = 0;
        for (var i = 0; i < history.Count; i++)
        {
            var transcript = history[i];
            var expiryTicks = transcript.EndedAt.Ticks + _transcriptTicks;
            if (expiryTicks <= nowTicks || !context.Participants.ContainsKey(transcript.NativeUserId))
                ForgetTranscript(context, transcript);
            else
            {
                if (kept != i) history[kept] = transcript;
                kept++;
                nextExpiryTicks = Math.Min(nextExpiryTicks, expiryTicks);
            }
        }
        if (kept < history.Count) history.RemoveRange(kept, history.Count - kept);
        context.NextExpiryTicks = nextExpiryTicks;
    }

    private static int Compare(ChannelVoiceTranscript a, ChannelVoiceTranscript b)
    {
        var order = a.StartedAt.CompareTo(b.StartedAt);
        return order == 0 ? a.Sequence.CompareTo(b.Sequence) : order;
    }

    // Speech of another route is dropped, not handed over: the room's session and roster stay.
    private static void Rebind(Context context, ChannelVoiceContextRoute route)
    {
        context.Transcripts.Clear();
        context.Events.Clear();
        context.Characters = 0;
        context.Evicted = 0;
        context.Rejected = 0;
        foreach (var participant in context.Participants.Values)
        {
            participant.DisplayName = null;
            ForgetSpeechAudio(context, participant);
        }
        context.Route = route;
    }

    private static void ForgetSpeechAudio(Context context, Participant participant)
    {
        foreach (var audio in participant.Speech) context.SpeechBytes -= audio.Pcm.Length;
        participant.Speech.Clear();
    }

    private sealed record SpeechAudio(byte[] Pcm, int SampleRate, int Channels, DateTime EndedAt);

    private static void ForgetTranscript(Context context, ChannelVoiceTranscript transcript)
    {
        context.Characters -= transcript.Text.Length;
        context.Events.Remove(transcript.EventKey);
        context.Evicted++;
    }

    private sealed class Participant(ChannelVoiceParticipant state, DateTime now)
    {
        internal readonly Guid Id = Guid.NewGuid();
        internal ChannelVoiceParticipant State = state;
        internal string? DisplayName;
        internal readonly DateTime FirstSeenAt = now;
        internal DateTime LastSeenAt = now;
        internal DateTime? LeftAt;
        // Utterance audio by end time, oldest first (see SpeechAudioRetention).
        internal readonly List<SpeechAudio> Speech = [];
    }

    private sealed class Context(ChannelAccountContext account, long revision, Guid sessionId, ChannelVoiceSession session, DateTime now)
    {
        internal readonly ChannelVoiceSessionLifetime Lifetime = new();
        internal readonly ChannelAccountContext Account = account;
        internal readonly long Revision = revision;
        internal readonly Guid SessionId = sessionId;
        internal ChannelVoiceSession Session = session;
        internal ChannelVoiceContextRoute? Route;
        internal DateTime ObservedAt = now;
        internal readonly Dictionary<string, Participant> Participants = new(StringComparer.Ordinal);
        internal readonly List<ChannelVoiceTranscript> Transcripts = [];
        internal readonly HashSet<string> Events = new(StringComparer.Ordinal);
        internal long Sequence;
        internal long Evicted;
        internal long Rejected;
        internal int Characters;
        internal long SpeechBytes;
        // A conservative lower bound for every retained departure/transcript
        // expiry. Rejoin/capacity removal may leave it early; a due prune makes
        // it exact again. DateTime ticks plus at most one day fit in Int64 even
        // beyond DateTime.MaxValue, so all valid clock/timestamp dates are safe.
        internal long NextExpiryTicks = long.MaxValue;
    }
}
