internal sealed record ChannelVoiceContextToken(
    long RuntimeRevision, Guid SessionId, long Sequence, string NativeUserId, Guid ParticipantId);

internal sealed record ChannelVoiceTranscript(
    string EventKey, string NativeMessageId, string NativeUserId, string? NativeUserDisplayName,
    string Text, DateTime StartedAt, DateTime EndedAt, DateTime TranscribedAt, long Sequence,
    string TimingSource = "receiver");

internal sealed record ChannelVoiceContextParticipant(
    string NativeUserId, string? DisplayName, bool Connected, DateTime FirstSeenAt,
    DateTime LastSeenAt, DateTime? LeftAt, ChannelVoiceParticipant VoiceState,
    IReadOnlyList<ChannelVoiceTranscript> Transcripts);

internal sealed record ChannelVoiceContextSnapshot(
    Guid SessionId, string ScopeId, string ConversationId, DateTime JoinedAt,
    DateTime ObservedAt, IReadOnlyList<ChannelVoiceContextParticipant> Participants,
    IReadOnlyList<ChannelVoiceTranscript> Transcripts, long EvictedTranscripts,
    long RejectedTranscripts,
    int TranscriptRetentionMinutes, int DepartedParticipantRetentionMinutes);

// Live, process-local state. A native account owns at most one context; immutable
// snapshots never expose mutable collections to API readers or STT consumers.
internal sealed class ChannelVoiceContextStore
{
    private readonly object _gate = new();
    private readonly Dictionary<Guid, Context> _accounts = [];
    private readonly TimeProvider _clock;
    private readonly int _transcriptMinutes;
    private readonly int _departedMinutes;
    private readonly int _maxTranscripts;
    private readonly int _maxCharacters;
    private readonly int _maxParticipants;
    private const int MaxAccounts = 16; // Same bound as managed native accounts.

    public ChannelVoiceContextStore(IConfiguration configuration) : this(configuration, TimeProvider.System) { }

    internal ChannelVoiceContextStore(IConfiguration configuration, TimeProvider clock)
    {
        _clock = clock;
        _transcriptMinutes = Setting(configuration, "TranscriptRetentionMinutes", 30, 1, 1_440);
        _departedMinutes = Setting(configuration, "DepartedParticipantRetentionMinutes", 10, 0, 1_440);
        _maxTranscripts = Setting(configuration, "MaxTranscriptsPerChannel", 2_000, 1, 100_000);
        _maxCharacters = Setting(configuration, "MaxTranscriptCharactersPerChannel", 1_000_000, 1, 10_000_000);
        _maxParticipants = Setting(configuration, "MaxRetainedParticipants", 10_000, 1, ChannelVoiceContract.MaxParticipants);
    }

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

    internal void Observe(ChannelAccountContext account, long revision, Guid? sessionId, ChannelVoiceSession session)
    {
        session = ChannelVoiceContract.Validate(session);
        lock (_gate)
        {
            if (_accounts.TryGetValue(account.Id, out var prior) && revision < prior.Revision) return;
            if (session.Status != "connected" || !session.CanListen || sessionId is null || sessionId == Guid.Empty)
            {
                _accounts.Remove(account.Id);
                return;
            }
            var now = _clock.GetUtcNow().UtcDateTime;
            var fresh = prior is null || prior.Account.OwnerUserId != account.OwnerUserId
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
                _accounts.Remove(account.Id);
                throw new ChannelProtocolException("Voice live context participant/account capacity exceeded; context was retired.");
            }
            foreach (var participant in context.Participants.Values)
                if (!present.Contains(participant.State.NativeUserId) && participant.LeftAt is null)
                    participant.LeftAt = now;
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
                utterance.NativeUserId, participant.Id);
            return true;
        }
    }

    // History retention cannot revoke an already captured allowed user's turn.
    // The worker still requires the original listening session and current ACL.
    internal bool IsSessionCurrent(ChannelAccountContext account, ChannelVoiceContextToken token)
    {
        lock (_gate)
            return _accounts.TryGetValue(account.Id, out var context)
                && context.Account.OwnerUserId == account.OwnerUserId
                && context.Revision == token.RuntimeRevision && context.SessionId == token.SessionId;
    }

    // The ingress worker supplies immutable text already validated by
    // ProviderSpeechContract. This store owns retention and session admission.
    internal bool Append(ChannelAccountContext account, ChannelVoiceContextToken token,
        CloakVoiceUtterance utterance, string text)
    {
        lock (_gate)
        {
            if (!TryFind(account, utterance.ScopeId, utterance.ConversationId, out var context)
                || context.Revision != token.RuntimeRevision || context.SessionId != token.SessionId) return false;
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
            if (end <= now - TimeSpan.FromMinutes(_transcriptMinutes)) return false;
            participant.DisplayName = utterance.NativeUserDisplayName ?? participant.DisplayName;
            context.Transcripts.Add(new(utterance.EventKey, utterance.NativeMessageId, utterance.NativeUserId,
                utterance.NativeUserDisplayName, text, start, end, now, token.Sequence));
            context.Events.Add(utterance.EventKey);
            context.Characters += text.Length;
            // Completion can arrive out of order. Retention evicts speech chronology,
            // never an arbitrary participant's history or the latest STT completion.
            context.Transcripts.Sort(Compare);
            while (context.Transcripts.Count > _maxTranscripts || context.Characters > _maxCharacters)
                RemoveTranscript(context, 0);
            return true;
        }
    }

    internal ChannelVoiceContextSnapshot? Read(ChannelAccountContext account, ChannelVoiceTarget target)
    {
        lock (_gate)
        {
            if (!TryFind(account, target.ScopeId, target.ConversationId, out var context)) return null;
            Prune(context, _clock.GetUtcNow().UtcDateTime);
            var transcripts = context.Transcripts.ToArray();
            var byUser = transcripts.ToLookup(t => t.NativeUserId, StringComparer.Ordinal);
            return new(context.SessionId, target.ScopeId, target.ConversationId, context.Session.JoinedAt!.Value,
                context.ObservedAt, context.Participants.Values.OrderBy(p => p.State.NativeUserId, StringComparer.Ordinal)
                    .Select(p => new ChannelVoiceContextParticipant(p.State.NativeUserId, p.DisplayName, p.LeftAt is null,
                        p.FirstSeenAt, p.LastSeenAt, p.LeftAt, p.State, byUser[p.State.NativeUserId].ToArray())).ToArray(),
                transcripts, context.Evicted, context.Rejected, _transcriptMinutes, _departedMinutes);
        }
    }

    internal void RemoveAccount(Guid accountId, long? runtimeRevision = null)
    {
        lock (_gate)
            if (_accounts.TryGetValue(accountId, out var context)
                && (runtimeRevision is null || context.Revision == runtimeRevision))
                _accounts.Remove(accountId);
    }

    internal void RemoveScope(Guid accountId, string scopeId, long? runtimeRevision = null)
    {
        lock (_gate)
            if (_accounts.TryGetValue(accountId, out var context) && context.Session.ScopeId == scopeId
                && (runtimeRevision is null || context.Revision == runtimeRevision))
                _accounts.Remove(accountId);
    }

    internal void RetainTargets(Guid accountId, IReadOnlyList<CloakVoiceTargetConfiguration> targets)
    {
        lock (_gate)
        {
            if (!_accounts.TryGetValue(accountId, out var context)) return;
            if (!targets.Any(t => t.ScopeId == context.Session.ScopeId && t.ConversationId == context.Session.ConversationId))
                _accounts.Remove(accountId);
            else
                Prune(context, _clock.GetUtcNow().UtcDateTime);
        }
    }

    private bool TryFind(ChannelAccountContext account, string scopeId, string channelId, out Context context)
    {
        if (_accounts.TryGetValue(account.Id, out context!) && context.Account.OwnerUserId == account.OwnerUserId
            && context.Session.ScopeId == scopeId && context.Session.ConversationId == channelId) return true;
        context = null!;
        return false;
    }

    private void Prune(Context context, DateTime now)
    {
        foreach (var id in context.Participants.Where(p => p.Value.LeftAt is { } left
                     && now - left >= TimeSpan.FromMinutes(_departedMinutes)).Select(p => p.Key).ToArray())
            context.Participants.Remove(id);
        for (var i = context.Transcripts.Count - 1; i >= 0; i--)
            if (context.Transcripts[i].EndedAt <= now - TimeSpan.FromMinutes(_transcriptMinutes)
                || !context.Participants.ContainsKey(context.Transcripts[i].NativeUserId)) RemoveTranscript(context, i);
    }

    private static int Compare(ChannelVoiceTranscript a, ChannelVoiceTranscript b)
    {
        var order = a.StartedAt.CompareTo(b.StartedAt);
        return order == 0 ? a.Sequence.CompareTo(b.Sequence) : order;
    }

    private static void RemoveTranscript(Context context, int index)
    {
        var transcript = context.Transcripts[index];
        context.Characters -= transcript.Text.Length;
        context.Events.Remove(transcript.EventKey);
        context.Transcripts.RemoveAt(index);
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
    }

    private sealed class Context(ChannelAccountContext account, long revision, Guid sessionId, ChannelVoiceSession session, DateTime now)
    {
        internal readonly ChannelAccountContext Account = account;
        internal readonly long Revision = revision;
        internal readonly Guid SessionId = sessionId;
        internal ChannelVoiceSession Session = session;
        internal DateTime ObservedAt = now;
        internal readonly Dictionary<string, Participant> Participants = new(StringComparer.Ordinal);
        internal readonly List<ChannelVoiceTranscript> Transcripts = [];
        internal readonly HashSet<string> Events = new(StringComparer.Ordinal);
        internal long Sequence;
        internal long Evicted;
        internal long Rejected;
        internal int Characters;
    }
}
