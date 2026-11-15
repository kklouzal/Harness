using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Npgsql;
using NpgsqlTypes;

/// <summary>
/// Shadow scoring of channel chatter (docs/channels.md "Shadow scoring", review/feature-audit-20261111/audience-r26-design.md):
/// every inbound human message of a multi-user Cloak binding, admitted or left unaddressed, is scored by the Audience
/// model after its admission decision and recorded in channel_addressee_scores with three decisions: live (what Harness
/// did), legacy (the name-anywhere rule before round 26) and shadow (rules + model, "T4" of the evaluation). Nothing here
/// changes what Harness does: it reads finished events and writes only its own rows.
/// </summary>
internal static class ChannelAddresseeScores
{
    // Schema 35: the scores, and the disposition detail of an unaddressed message ("name mentioned, not called").
    internal const string SchemaSql = """
        ALTER TABLE channel_inbound_events ADD COLUMN IF NOT EXISTS disposition_detail text;
        DO $disposition_detail$ BEGIN
            ALTER TABLE channel_inbound_events ADD CONSTRAINT channel_inbound_events_disposition_detail_check
                CHECK (disposition_detail IS NULL OR disposition_detail IN ('name_mentioned'));
        EXCEPTION WHEN duplicate_object THEN NULL;
        END $disposition_detail$;
        -- The binding's messages by time: shadow scoring reads a binding's recent speakers and lines.
        CREATE INDEX IF NOT EXISTS channel_inbound_events_binding_time_idx
            ON channel_inbound_events (binding_id, created_at) WHERE kind = 'message';
        CREATE INDEX IF NOT EXISTS channel_voice_outbox_binding_time_idx
            ON channel_voice_outbox (binding_id, created_at);
        CREATE TABLE IF NOT EXISTS channel_addressee_scores (
            event_id uuid PRIMARY KEY REFERENCES channel_inbound_events (id) ON DELETE CASCADE,
            owner_user_id uuid NOT NULL REFERENCES users (id) ON DELETE CASCADE,
            binding_id uuid NOT NULL,
            conversation_id uuid NOT NULL REFERENCES conversations (id) ON DELETE CASCADE,
            channel_mode text NOT NULL CHECK (channel_mode IN ('voice', 'text')),
            occurred_at timestamp with time zone NOT NULL,
            scored_at timestamp with time zone NOT NULL DEFAULT clock_timestamp(),
            release text NOT NULL CHECK (char_length(release) BETWEEN 1 AND 40),
            latency_ms real CHECK (latency_ms IS NULL OR latency_ms >= 0),
            agent_probability double precision CHECK (agent_probability IS NULL OR agent_probability BETWEEN 0 AND 1),
            unclear double precision CHECK (unclear IS NULL OR unclear BETWEEN 0 AND 1),
            to_group double precision CHECK (to_group IS NULL OR to_group BETWEEN 0 AND 1),
            -- [{ label, isAgent, probability }] in request order, the agent first; NULL once the event's payload is pruned.
            people jsonb CHECK (people IS NULL OR (jsonb_typeof(people) = 'array' AND jsonb_array_length(people) <= 8)),
            live_decision text NOT NULL CHECK (live_decision IN ('respond', 'ignore')),
            live_reason text NOT NULL CHECK (live_reason IN ('call', 'mention', 'native', 'always', 'none')),
            legacy_decision text NOT NULL CHECK (legacy_decision IN ('respond', 'ignore')),
            shadow_decision text CHECK (shadow_decision IS NULL OR shadow_decision IN ('respond', 'ignore')),
            shadow_reason text CHECK (shadow_reason IS NULL OR shadow_reason IN ('call', 'score', 'follow_up', 'native', 'always', 'none')),
            history_lines smallint NOT NULL CHECK (history_lines BETWEEN 0 AND 4),
            error text CHECK (error IS NULL OR char_length(error) BETWEEN 1 AND 1000),
            CHECK ((error IS NULL) = (shadow_decision IS NOT NULL AND shadow_reason IS NOT NULL AND agent_probability IS NOT NULL
                AND unclear IS NOT NULL AND to_group IS NOT NULL AND latency_ms IS NOT NULL))
        );
        CREATE INDEX IF NOT EXISTS channel_addressee_scores_conversation_idx
            ON channel_addressee_scores (conversation_id, occurred_at, event_id);
        """;

    // Schema 38: a score describes the event's stored text, so it follows that text (docs/channels.md "Shadow scoring").
    // Every change of the text or of the turn revision fires it. The text replaced (an edit: the message is decided again,
    // ChannelMessageMutations, ChannelAddressedTurns.MutateUnaddressedAsync) or a new turn revision: the score was of the
    // old text and decision, so the row goes, and a new text is scored again, live or by the shadow worker. The text gone
    // (a delete, whether it erases the text or, for an admitted message whose run it cancels, replaces it with the deletion
    // marker; or retention pruning of the payload): the people's labels, personal data like the text, go with it and the
    // numbers stay, and the shadow worker never scores the marker. Before schema 38 only a new turn revision fired, so a
    // deleted message, and an edit of an admitted message whose run had not finished, kept the labels.
    internal const string RetireSql = """
        CREATE OR REPLACE FUNCTION harness_retire_edited_addressee_score() RETURNS trigger LANGUAGE plpgsql AS $function$
        BEGIN
            IF NEW.content IS NULL OR NEW.disposition = 'message_deleted' THEN
                UPDATE channel_addressee_scores SET people = NULL WHERE event_id = NEW.id AND people IS NOT NULL;
            ELSE
                DELETE FROM channel_addressee_scores WHERE event_id = NEW.id;
            END IF;
            RETURN NULL;
        END $function$;
        DROP TRIGGER IF EXISTS channel_inbound_events_retire_addressee_score ON channel_inbound_events;
        CREATE TRIGGER channel_inbound_events_retire_addressee_score AFTER UPDATE OF content, turn_revision ON channel_inbound_events
            FOR EACH ROW WHEN (NEW.turn_revision IS DISTINCT FROM OLD.turn_revision OR NEW.content IS DISTINCT FROM OLD.content)
            EXECUTE FUNCTION harness_retire_edited_addressee_score();
        -- Rows of messages deleted before schema 38 kept their labels.
        UPDATE channel_addressee_scores s SET people = NULL FROM channel_inbound_events e
            WHERE e.id = s.event_id AND (e.content IS NULL OR e.disposition = 'message_deleted') AND s.people IS NOT NULL;
        """;
}

/// <summary>
/// A person who could be addressed: one who wrote or spoke in the binding in the week before the line (activity: Σ exp(−age
/// / 5 min) over the last 30 minutes, and the week's line count), or, in voice, one present in the room (zero activity when
/// silent). <see cref="LastSpokeAt"/> is their last line before the line; <see cref="UserName"/> tells equal labels apart.
/// </summary>
internal sealed record ShadowHuman(string NativeUserId, string Label, double RecentActivity, long WeekActivity,
    DateTime? LastSpokeAt = null, string? UserName = null);

/// <summary>Where a scene's people came from (channel_addressee_scores.roster_source, docs/channels.md "Audience roster").</summary>
internal static class AudienceRosterSource
{
    /// <summary>Voice: the people in the room at the line's time, from the presence timeline.</summary>
    internal const string Presence = "presence";
    /// <summary>Voice, presence not known for the line's time: the people who spoke in the 10 minutes before it.</summary>
    internal const string RecentSpeakers = "recent_speakers";
    /// <summary>Text: the people who wrote in the binding in the week before the line.</summary>
    internal const string Activity = "activity";
}

/// <summary>
/// How crowded the line's room was: <see cref="Present"/> people in the room besides the bot and the speaker (null when
/// presence is not known), <see cref="Speakers"/> people besides the speaker who spoke in the 5 minutes before the line,
/// and whether either passed its limit (<see cref="AudienceRoster"/>).
/// </summary>
internal sealed record ShadowCrowd(int? Present, int Speakers, bool Crowded)
{
    internal static readonly ShadowCrowd None = new(null, 0, false);
}

/// <summary>
/// An earlier line of the binding: a human's (<see cref="NativeUserId"/>) or the agent's reply (null), with the human
/// whose message triggered that reply (<see cref="TriggeredBy"/>).
/// </summary>
internal sealed record ShadowLine(DateTime At, string? NativeUserId, string Text, string? TriggeredBy = null);

/// <summary>
/// The agent's last reply before the line: whom it answered, when it ended (playback end, or sent; a voice reply still
/// playing ends at the line), when it began (playback start, or sent) and whether it ended with a question.
/// </summary>
internal sealed record ShadowReply(string? TriggeredBy, DateTime EndedAt, DateTime? StartedAt = null, bool AskedQuestion = false)
{
    /// <summary>Whether a reply's text ends with a question mark (after trailing space, quotes and emphasis marks).</summary>
    internal static bool AsksQuestion(string text) => text.TrimEnd().TrimEnd('"', '\'', '*').EndsWith('?');
}

/// <summary>Everything one score reads, from the database or a test (<c>AgentPronouns</c>: the agent's, none when null).</summary>
internal sealed record ShadowScene(
    string ChannelMode, string AgentName, string SpeakerNativeUserId, string Text, DateTime At,
    IReadOnlyList<ShadowHuman> Humans, IReadOnlyList<ShadowLine> Earlier, ShadowReply? LastReply,
    string RosterSource = AudienceRosterSource.Activity, ShadowCrowd? Crowd = null, IReadOnlyList<string>? AgentPronouns = null)
{
    internal ShadowCrowd CrowdOrNone => Crowd ?? ShadowCrowd.None;
}

/// <summary>What Harness did with the message: its live decision, and which rule decided it.</summary>
internal sealed record ShadowLive(bool Responded, string Reason);

internal sealed record ShadowDecisions(string Live, string LiveReason, string Legacy, string? Shadow, string? ShadowReason);

/// <summary>The request construction and decisions of shadow scoring, without storage (the design's "Request construction").</summary>
internal static class ChannelAddresseeRequests
{
    internal const string AgentId = "agent";
    internal const int MaxOthers = AudienceRequest.MaxPresent - 1;
    internal static readonly TimeSpan RecentWindow = TimeSpan.FromMinutes(30);
    internal static readonly TimeSpan RecentHalfLife = TimeSpan.FromMinutes(5); // the e-folding time of exp(-age / 5 min)
    internal static readonly TimeSpan WeekWindow = TimeSpan.FromDays(7);
    /// <summary>Voice: whoever spoke this recently before the line always gets a card (most recent first).</summary>
    internal static readonly TimeSpan ReservedWindow = TimeSpan.FromSeconds(180);
    /// <summary>Voice: the recent speakers that stand in for the room when its presence at the line's time is not known.</summary>
    internal static readonly TimeSpan RecentSpeakersWindow = TimeSpan.FromMinutes(10);
    /// <summary>The window of the crowd's speaker count.</summary>
    internal static readonly TimeSpan CrowdWindow = TimeSpan.FromSeconds(300);
    /// <summary>Voice: the weight of recent activity in the blended rank, the rest going to the week's (each scaled by its maximum).</summary>
    internal const double RecentWeight = 0.7;
    internal static readonly TimeSpan VoiceHistoryWindow = TimeSpan.FromSeconds(120);
    internal static readonly TimeSpan TextHistoryWindow = TimeSpan.FromMinutes(10);
    internal static readonly TimeSpan FollowUpWindow = TimeSpan.FromSeconds(20);
    internal const double NamedThreshold = 0.9;
    internal const double FollowUpThreshold = 0.999;

    internal static readonly AudienceFeature[] VoiceAgentFeatures =
    [
        new("role", "AI voice assistant"), new("presents as", "a voice with no body"), new("doing", "listening, answers when spoken to"),
    ];
    internal static readonly AudienceFeature[] TextAgentFeatures =
    [
        new("role", "AI assistant"), new("presents as", "a bot in the chat"), new("doing", "reading, answers when addressed"),
    ];

    internal static TimeSpan HistoryWindow(string channelMode) => channelMode == "voice" ? VoiceHistoryWindow : TextHistoryWindow;

    /// <summary>An opaque, stable card id for a native user (never shown to the model).</summary>
    internal static string PersonId(string nativeUserId) =>
        "p" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(nativeUserId)))[..16];

    /// <summary>A card label: sanitized as sender labels are, at most 40 code points, never empty.</summary>
    internal static string Label(string? name) =>
        ChannelSenderLabel.Sanitize(name) is { } sanitized ? PythonText.RightStrip(PythonText.TakeCodePoints(sanitized, AudienceRequest.MaxLabelCodePoints))
            : ChannelSenderLabel.UnknownSender;

    /// <summary>A line as the model reads it: whitespace runs collapsed, at most 400 code points.</summary>
    internal static string Clip(string text) =>
        PythonText.TakeCodePoints(PythonText.CollapseSpace(text), AudienceRequest.MaxTextCodePoints);

    /// <summary>
    /// The people besides the speaker, at most seven. Text: by recency-weighted activity (Σ exp(−age / 5 min) over the last
    /// 30 minutes), then by activity over the last week, then by label and native id (a deterministic order). Voice: first
    /// everyone who spoke in the <see cref="ReservedWindow"/> before the line or whose line the agent answered in the
    /// history window (most recent first), then the rest by <see cref="Blend"/>; the chosen are listed in blended order.
    /// </summary>
    internal static IReadOnlyList<ShadowHuman> Others(ShadowScene scene)
    {
        var others = scene.Humans.Where(human => human.NativeUserId != scene.SpeakerNativeUserId).ToArray();
        if (scene.ChannelMode != "voice")
            return [.. others.OrderByDescending(human => human.RecentActivity).ThenByDescending(human => human.WeekActivity)
                .ThenBy(human => human.Label, StringComparer.Ordinal).ThenBy(human => human.NativeUserId, StringComparer.Ordinal)
                .Take(MaxOthers)];
        var blended = Blend(others);
        var from = scene.At - HistoryWindow(scene.ChannelMode);
        var answered = scene.Earlier.Where(line => line.NativeUserId is null && line.TriggeredBy is not null && line.At < scene.At && line.At >= from)
            .Select(line => line.TriggeredBy!).ToHashSet(StringComparer.Ordinal);
        var reserved = others
            .Where(human => human.LastSpokeAt is { } spoke && spoke >= scene.At - ReservedWindow || answered.Contains(human.NativeUserId))
            .OrderByDescending(human => human.LastSpokeAt ?? DateTime.MinValue).ThenBy(human => human.NativeUserId, StringComparer.Ordinal)
            .Take(MaxOthers).ToHashSet();
        var chosen = reserved.Concat(blended.Where(human => !reserved.Contains(human)).Take(MaxOthers - reserved.Count)).ToHashSet();
        return [.. blended.Where(chosen.Contains)];
    }

    /// <summary>
    /// Voice ranking: score = 0.7 · recent / max recent + 0.3 · week / max week over the candidates (a term is 0 when its
    /// maximum is), so both terms share one scale whatever the window lengths; then recent, week, label and native id.
    /// </summary>
    internal static IReadOnlyList<ShadowHuman> Blend(IReadOnlyCollection<ShadowHuman> humans)
    {
        var maxRecent = humans.Count == 0 ? 0 : humans.Max(human => human.RecentActivity);
        var maxWeek = humans.Count == 0 ? 0 : humans.Max(human => human.WeekActivity);
        double Score(ShadowHuman human) => (maxRecent > 0 ? RecentWeight * human.RecentActivity / maxRecent : 0)
            + (maxWeek > 0 ? (1 - RecentWeight) * human.WeekActivity / maxWeek : 0);
        return [.. humans.OrderByDescending(Score).ThenByDescending(human => human.RecentActivity).ThenByDescending(human => human.WeekActivity)
            .ThenBy(human => human.Label, StringComparer.Ordinal).ThenBy(human => human.NativeUserId, StringComparer.Ordinal)];
    }

    /// <summary>
    /// The cards' labels, told apart: a person whose label equals the agent's or another chosen person's (ignoring case)
    /// gets their username in parentheses when that differs; any still equal are numbered by native id ("Sam (2)"). The
    /// suffix is kept whole within the 40 code points.
    /// </summary>
    internal static IReadOnlyList<string> DistinctLabels(string agentLabel, IReadOnlyList<ShadowHuman> others)
    {
        var comparer = StringComparer.OrdinalIgnoreCase;
        static string Suffixed(string label, string suffix) =>
            PythonText.RightStrip(PythonText.TakeCodePoints(label, Math.Max(1, AudienceRequest.MaxLabelCodePoints - suffix.EnumerateRunes().Count())))
            + suffix;
        bool Collides(int index, IReadOnlyList<string> labels) => comparer.Equals(labels[index], agentLabel)
            || labels.Where((label, other) => other != index && comparer.Equals(label, labels[index])).Any();
        var labels = others.Select(human => human.Label).ToArray();
        var first = labels.ToArray();
        for (var index = 0; index < labels.Length; index++)
            if (Collides(index, first) && Label(others[index].UserName) is var name && others[index].UserName is not null
                && !comparer.Equals(name, others[index].Label))
                labels[index] = Suffixed(others[index].Label, $" ({name})");
        var second = labels.ToArray();
        foreach (var group in Enumerable.Range(0, labels.Length).Where(index => Collides(index, second))
                     .GroupBy(index => second[index], comparer))
        {
            var number = comparer.Equals(group.Key, agentLabel) ? 2 : 1;
            foreach (var index in group.OrderBy(index => others[index].NativeUserId, StringComparer.Ordinal))
                labels[index] = number++ == 1 ? second[index] : Suffixed(second[index], $" ({number - 1})");
        }
        return labels;
    }

    /// <summary>The request: the agent's card first, then the others; the last lines (up to 4) within the window, oldest first.</summary>
    internal static AudienceRequest Build(ShadowScene scene)
    {
        var others = Others(scene);
        var ids = others.ToDictionary(human => human.NativeUserId, human => PersonId(human.NativeUserId), StringComparer.Ordinal);
        var agentName = Label(scene.AgentName);
        var present = new List<AudienceCard>
        {
            new(AgentId, agentName, [], scene.ChannelMode == "voice" ? VoiceAgentFeatures : TextAgentFeatures),
        };
        var labels = DistinctLabels(agentName, others);
        present.AddRange(others.Select((human, index) => new AudienceCard(ids[human.NativeUserId], labels[index], [], [])));
        string? As(string? nativeUserId) => nativeUserId is null ? null
            : nativeUserId == scene.SpeakerNativeUserId ? AudienceRequest.Player
            : ids.GetValueOrDefault(nativeUserId);
        var history = new List<AudienceHistoryLine>();
        var from = scene.At - HistoryWindow(scene.ChannelMode);
        foreach (var line in scene.Earlier.Where(line => line.At < scene.At && line.At >= from).OrderByDescending(line => line.At))
        {
            if (history.Count == AudienceRequest.MaxHistory) break;
            var text = Clip(line.Text);
            if (text.Length == 0) continue;
            string speaker;
            IReadOnlyList<string> to;
            if (line.NativeUserId is null)
            {
                speaker = AgentId;
                to = As(line.TriggeredBy) is { } triggered ? [triggered] : [];
            }
            else
            {
                // A line whose speaker is not among the people is left out, as the reference request builder does.
                if (As(line.NativeUserId) is not { } human) continue;
                speaker = human;
                to = ChannelAgentNameMatcher.Classify(line.Text, scene.AgentName) == ChannelNameUse.Called ? [AgentId] : [];
            }
            history.Add(new(speaker, to, text));
        }
        history.Reverse();
        return new(Clip(scene.Text), present, history);
    }

    /// <summary>
    /// The three decisions. Legacy: respond whenever the name is present (the rule before round 26) or Harness responded
    /// anyway. Shadow ("T4"): with the name present, respond when it is called or P(agent) ≥ 0.9; without it, respond only
    /// to a sure follow-up (P(agent) ≥ 0.999, neither unclear nor for the group, the agent's last reply went to this
    /// speaker and ended at most 20 s before the line). The rule replaces only the name rule: a message Harness answered
    /// for another reason (a bot mention or reply, "native"; a command, an answer, a binding without the requirement,
    /// "always") passes under it too, as under legacy. Null shadow when there is no model answer.
    /// </summary>
    internal static ShadowDecisions Decide(ShadowScene scene, ShadowLive live, AudienceAnswer? answer)
    {
        var present = ChannelAgentNameMatcher.IsPresent(scene.Text, scene.AgentName);
        var called = present && ChannelAgentNameMatcher.Classify(scene.Text, scene.AgentName) == ChannelNameUse.Called;
        // Legacy did not know Audience: a message admitted only by the binding's Audience threshold stays as legacy read it.
        var legacy = present || live.Responded && live.Reason != ChannelAudienceAdmission.LiveReason;
        string? shadow = null, reason = null;
        if (answer is not null)
        {
            var agent = answer.Probabilities[0];
            (shadow, reason) = present
                ? called ? ("respond", "call") : agent >= NamedThreshold ? ("respond", "score") : ("ignore", "none")
                : agent >= FollowUpThreshold && answer.ToGroup < 0.5 && answer.Unclear < 0.5
                    && scene.LastReply is { } reply && reply.TriggeredBy == scene.SpeakerNativeUserId
                    && scene.At - reply.EndedAt <= FollowUpWindow
                    ? ("respond", "follow_up") : ("ignore", "none");
            if (shadow == "ignore" && live.Responded && live.Reason is "native" or "always") (shadow, reason) = ("respond", live.Reason);
        }
        return new(live.Responded ? "respond" : "ignore", live.Reason, legacy ? "respond" : "ignore", shadow, reason);
    }
}

/// <summary>
/// The process's Audience model, loaded on first use and kept for the process's life (shared by every host the process
/// runs, so test hosts load it once). A failed load is retried after <see cref="RetryAfter"/>; until then every score
/// records the failure.
/// </summary>
internal sealed class AudienceModelHost(string directory, int threads, TimeProvider clock)
{
    internal static readonly TimeSpan RetryAfter = TimeSpan.FromMinutes(10);
    private static readonly object Gate = new();
    private static readonly Dictionary<(string, int), AudienceModel> Loaded = [];
    private (DateTimeOffset At, string Error)? _failure;
    private volatile AudienceModel? _loaded;
    private volatile string? _lastError;

    internal static AudienceModelHost FromConfiguration(IConfiguration configuration, TimeProvider clock)
    {
        var directory = configuration["Channels:Audience:ModelDirectory"] is { Length: > 0 } configured
            ? configured : Path.Combine(AppContext.BaseDirectory, "AudienceModel");
        var threads = configuration["Channels:Audience:Threads"] is { } raw
            ? int.TryParse(raw, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var value) && value is >= 1 and <= 8
                ? value : throw new InvalidOperationException("Channels:Audience:Threads must be between 1 and 8.")
            : 1;
        return new(Path.GetFullPath(directory), threads, clock);
    }

    /// <summary>The model once <see cref="Get"/> has returned it, without waiting for a load in progress.</summary>
    internal AudienceModel? Current => _loaded;

    /// <summary>
    /// The error of the latest failed load (<c>model_unavailable: …</c>, bounded), without waiting for a load in progress;
    /// null before any failure and after a load succeeds.
    /// </summary>
    internal string? LastError => _lastError;

    /// <summary>The model, or the reason there is none.</summary>
    internal (AudienceModel? Model, string? Error) Get()
    {
        lock (Gate)
        {
            if (Loaded.TryGetValue((directory, threads), out var model)) return (_loaded = model, null);
            if (_failure is { } failure && clock.GetUtcNow() - failure.At < RetryAfter) return (null, failure.Error);
            try
            {
                if (!AudienceModel.IsPresent(directory))
                    throw new FileNotFoundException($"The Audience model files are missing from {directory}.");
                model = AudienceModel.Load(directory, threads);
                Loaded.Add((directory, threads), model);
                _loaded = model;
                _failure = null;
                _lastError = null;
                return (model, null);
            }
            catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException
                or JsonException or KeyNotFoundException or Microsoft.ML.OnnxRuntime.OnnxRuntimeException)
            {
                var error = TextBounds.BoundDiagnostic($"model_unavailable: {exception.Message}", 1_000);
                _failure = (clock.GetUtcNow(), error);
                _lastError = error;
                return (null, error);
            }
        }
    }
}

/// <summary>
/// The background worker that scores. Admission and edits only signal a binding (<see cref="Notify"/>); the worker reads
/// that binding's finished, unscored messages of the last day (and older ones edited in it) and scores them oldest first,
/// one at a time, so scoring never
/// waits on admission and admission never waits on scoring. The signal queue is bounded: when it is full the signal is
/// dropped (logged), never the message, and the periodic sweep (every <see cref="SweepInterval"/>, and at start) scores
/// what a dropped signal left. A score that cannot be computed records its error.
/// </summary>
internal sealed class ChannelAddresseeShadowWorker(
    IConfiguration configuration,
    AudienceModelHost models,
    UserNotificationBroadcaster notifications,
    DatabaseInitializationReadiness readiness,
    TimeProvider clock,
    ILogger<ChannelAddresseeShadowWorker> logger,
    AudienceRoster roster,
    ChannelAudienceAdmission? audienceAdmission = null) : BackgroundService
{
    private readonly bool _enabled = configuration["Channels:Audience:Enabled"] is not { } enabled
        || (bool.TryParse(enabled, out var value) ? value : throw new InvalidOperationException("Channels:Audience:Enabled must be true or false."));
    internal const int QueueCapacity = 256;
    internal const int BatchSize = 32;
    internal static readonly TimeSpan Lookback = TimeSpan.FromDays(1);
    internal static readonly TimeSpan SweepInterval = TimeSpan.FromMinutes(10);

    private readonly string _connectionString = configuration.GetConnectionString("Postgres")
        ?? throw new InvalidOperationException("Required configuration 'ConnectionStrings:Postgres' is missing or empty.");
    private readonly Channel<(Guid Owner, Guid Binding)> _queue = Channel.CreateBounded<(Guid, Guid)>(
        new BoundedChannelOptions(QueueCapacity) { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });
    private readonly HashSet<(Guid, Guid)> _pending = [];
    private long _dropped;

    /// <summary>A message of this binding reached its admission decision: score what is new there.</summary>
    internal void Notify(Guid ownerUserId, Guid bindingId)
    {
        if (!_enabled) return;
        lock (_pending)
            if (!_pending.Add((ownerUserId, bindingId))) return;
        if (_queue.Writer.TryWrite((ownerUserId, bindingId))) return;
        lock (_pending) _pending.Remove((ownerUserId, bindingId));
        if (Interlocked.Increment(ref _dropped) % 100 == 1 && logger.IsEnabled(LogLevel.Warning))
            logger.LogWarning("The shadow scoring queue is full; binding {BindingId} waits for the next sweep ({Dropped} signals dropped)",
                bindingId, Interlocked.Read(ref _dropped));
    }

    /// <summary>Whether a signal of the binding waits for the worker (<see cref="Notify"/>).</summary>
    internal bool IsSignalled(Guid ownerUserId, Guid bindingId)
    {
        lock (_pending) return _pending.Contains((ownerUserId, bindingId));
    }

    /// <summary>
    /// A native edit or delete changed message <paramref name="eventId"/> (ChannelMessageMutationService, after its commit). A
    /// message of a multi-user Cloak binding is chatter: the page showing its conversation (the one its score names, else the
    /// one a new score would name) hears of it, and an edit (<paramref name="textChanged"/>), whose score the edit retired
    /// (<see cref="ChannelAddresseeScores.RetireSql"/>), is scored again now, not at the next sweep. A failure is logged,
    /// never the mutation's: the sweep scores it, and the page reads the item on its next change or reconnect.
    /// </summary>
    internal async Task AnnounceMutationAsync(Guid ownerUserId, Guid eventId, bool textChanged, CancellationToken cancellationToken)
    {
        try
        {
            Guid bindingId, conversationId;
            await using (var ownerDb = await OwnerDb.ScopeAsync(_connectionString, ownerUserId, cancellationToken))
            {
                await using var command = new NpgsqlCommand("""
                    SELECT b.id, COALESCE(s.conversation_id,
                        (SELECT c.id FROM conversations c WHERE c.id=e.conversation_id AND c.owner_user_id=e.owner_user_id), b.conversation_id)
                    FROM channel_inbound_events e
                    JOIN channel_bindings b ON b.id=e.binding_id AND b.owner_user_id=e.owner_user_id AND b.multi_user
                    JOIN channel_accounts a ON a.id=b.account_id AND a.type='cloak'
                    LEFT JOIN channel_addressee_scores s ON s.event_id=e.id
                    WHERE e.id=@event AND e.owner_user_id=@owner AND e.kind='message';
                    """, ownerDb.Connection);
                command.Parameters.AddWithValue("event", eventId);
                command.Parameters.AddWithValue("owner", ownerUserId);
                await using var reader = await command.ExecuteReaderAsync(cancellationToken);
                if (!await reader.ReadAsync(cancellationToken)) return;
                (bindingId, conversationId) = (reader.GetGuid(0), reader.GetGuid(1));
            }
            notifications.NotifyChannelChatter(ownerUserId, conversationId, eventId);
            if (textChanged) Notify(ownerUserId, bindingId);
        }
        catch (Exception exception)
        {
            if (logger.IsEnabled(LogLevel.Warning))
                logger.LogWarning(exception, "Announcing the change of channel message {EventId} to its chatter failed", eventId);
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_enabled) return;
        try { await readiness.WaitAsync(stoppingToken); }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
        using var sweep = new PeriodicTimer(SweepInterval, clock);
        var sweeping = SweepAsync(sweep, stoppingToken);
        try
        {
            await foreach (var (owner, binding) in _queue.Reader.ReadAllAsync(stoppingToken))
            {
                lock (_pending) _pending.Remove((owner, binding));
                try { await ScoreBindingAsync(owner, binding, stoppingToken); }
                catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
                {
                    if (logger.IsEnabled(LogLevel.Warning))
                        logger.LogWarning(exception, "Shadow scoring of binding {BindingId} failed; the next signal or sweep retries it", binding);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        await sweeping;
    }

    // At start and then periodically: every multi-user Cloak binding is signalled.
    private async Task SweepAsync(PeriodicTimer timer, CancellationToken cancellationToken)
    {
        try
        {
            do
            {
                try
                {
                    foreach (var owner in await AccountDirectory.AllOwnersAsync(_connectionString, cancellationToken))
                    {
                        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, owner, cancellationToken);
                        await using var command = new NpgsqlCommand("""
                            SELECT b.id FROM channel_bindings b JOIN channel_accounts a ON a.id=b.account_id
                            WHERE b.owner_user_id=@owner AND b.multi_user AND a.type='cloak';
                            """, ownerDb.Connection);
                        command.Parameters.AddWithValue("owner", owner);
                        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
                        while (await reader.ReadAsync(cancellationToken)) Notify(owner, reader.GetGuid(0));
                    }
                }
                catch (Exception exception) when (exception is NpgsqlException or TimeoutException or InvalidOperationException
                    && !cancellationToken.IsCancellationRequested)
                {
                    if (logger.IsEnabled(LogLevel.Warning)) logger.LogWarning(exception, "The shadow scoring sweep failed");
                }
            }
            while (await timer.WaitForNextTickAsync(cancellationToken));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
    }

    /// <summary>
    /// What scoring reads of the binding: its mode, the agent's name, its own conversation, the bot's native id, for a
    /// voice binding its room (whose presence timeline gives the people), and the agent's pronouns (none when null).
    /// </summary>
    internal sealed record Binding(string ChannelMode, string AgentName, Guid ConversationId, string? BotId, ChannelVoiceRoom? Room = null,
        IReadOnlyList<string>? AgentPronouns = null);

    private sealed record Pending(Guid Id, string NativeUserId, string Content, DateTime At, Guid ConversationId, bool Admitted,
        string? Detail, bool Native, int TurnRevision);

    // Each read and each write is its own short transaction: nothing is held while the model runs, and the events are
    // locked only by the row's insert (InsertAsync), never while the model runs, so admission (which updates them, for example
    // to mark carried context) waits on scoring at most for that insert. Two scorers of one event (another server process)
    // both compute it; the first row stays.
    internal async Task<int> ScoreBindingAsync(Guid ownerUserId, Guid bindingId, CancellationToken cancellationToken)
    {
        var scored = 0;
        while (true)
        {
            Binding? binding;
            List<Pending> pending;
            await using (var ownerDb = await OwnerDb.ScopeAsync(_connectionString, ownerUserId, cancellationToken))
            {
                binding = await ReadBindingAsync(ownerDb.Connection, ownerUserId, bindingId, cancellationToken);
                if (binding is null) return scored;
                pending = await ReadPendingAsync(ownerDb.Connection, ownerUserId, bindingId, binding, cancellationToken);
            }
            var written = new List<Pending>();
            foreach (var item in pending)
            {
                // Scored live right now, before its admission decision (ChannelAudienceAdmission), which writes its row: the
                // signal sent when that message is finished brings the worker back to anything left.
                if (audienceAdmission?.IsScoring(item.Id) == true) continue;
                ShadowScene scene;
                await using (var ownerDb = await OwnerDb.ScopeAsync(_connectionString, ownerUserId, cancellationToken))
                    scene = await ReadSceneAsync(ownerDb.Connection, roster, ownerUserId, bindingId, binding, item.Id, item.NativeUserId,
                        item.Content, item.At, cancellationToken);
                // What admission did, as the event records it: an admitted message's text may have been edited since (it is
                // not decided again while its run is queued or running), so the threshold's admission is its detail.
                var live = new ShadowLive(item.Admitted,
                    !item.Admitted ? item.Detail == ChannelAgentNameMatcher.NameMentionedDetail ? "mention" : "none"
                    : item.Detail == ChannelAudienceAdmission.LiveReason ? ChannelAudienceAdmission.LiveReason
                    : item.Native ? "native"
                    : ChannelAgentNameMatcher.Classify(item.Content, binding.AgentName, speech: binding.ChannelMode == "voice") == ChannelNameUse.Called ? "call" : "always");
                var request = ChannelAddresseeRequests.Build(scene);
                AudienceAnswer? answer = null;
                double? latency = null;
                string? error = null;
                var (model, unavailable) = models.Get();
                if (model is null) error = unavailable;
                else if (request.Text.Length == 0) error = "empty_text";
                else
                {
                    var started = clock.GetTimestamp();
                    try
                    {
                        answer = await Task.Run(() => model.Answer(request), cancellationToken);
                        latency = clock.GetElapsedTime(started).TotalMilliseconds;
                    }
                    // Any failure of this one line (the runtime's, or the tokenizer's or feature builder's on unforeseen text) is
                    // its error row: rethrown, it would stop the binding's later lines behind it until they leave the day.
                    catch (Exception exception) when (exception is not OperationCanceledException)
                    {
                        error = TextBounds.BoundDiagnostic($"inference_failed: {exception.GetType().Name}: {exception.Message}", 1_000);
                    }
                }
                var decisions = ChannelAddresseeRequests.Decide(scene, live, answer);
                try
                {
                    await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, ownerUserId, cancellationToken);
                    // A message deleted or edited since it was read is not written (an edited one is read again next time).
                    if (!await InsertAsync(ownerDb.Connection, ownerUserId, bindingId, binding, item.Id, item.TurnRevision, item.ConversationId,
                            item.At, scene, request, answer, latency, decisions, error, cancellationToken))
                        continue;
                    await ownerDb.CommitAsync(cancellationToken);
                }
                catch (PostgresException exception) when (exception.SqlState is PostgresErrorCodes.ForeignKeyViolation)
                {
                    // The event or its conversation was deleted meanwhile: nothing to score.
                    continue;
                }
                written.Add(item);
                scored++;
                notifications.NotifyChannelChatter(ownerUserId, item.ConversationId, item.Id);
            }
            await NotifyCarriedAsync(_connectionString, notifications, ownerUserId,
                written.Where(item => item.Admitted).Select(item => item.Id).ToArray(), cancellationToken);
            if (pending.Count < BatchSize || written.Count == 0) return scored;
        }
    }

    /// <summary>
    /// Scored text messages that the newly scored addressed messages (<paramref name="admitted"/>) carried as context
    /// change state in the chatter view (dormant to carried): tell the page. The shadow worker calls it for the rows it
    /// wrote, live admission (<see cref="ChannelAudienceAdmission.Verdict.AnnounceCarriedAsync"/>) once its message was admitted.
    /// </summary>
    internal static async Task NotifyCarriedAsync(string connectionString, UserNotificationBroadcaster notifications, Guid ownerUserId,
        Guid[] admitted, CancellationToken cancellationToken)
    {
        if (admitted.Length == 0) return;
        await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, ownerUserId, cancellationToken);
        await using var command = new NpgsqlCommand("""
            SELECT s.event_id, s.conversation_id FROM channel_inbound_events e
            JOIN channel_addressee_scores s ON s.event_id=e.id
            WHERE e.owner_user_id=@owner AND e.context_event_id = ANY(@ids);
            """, ownerDb.Connection);
        command.Parameters.AddWithValue("owner", ownerUserId);
        command.Parameters.AddWithValue("ids", admitted);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            notifications.NotifyChannelChatter(ownerUserId, reader.GetGuid(1), reader.GetGuid(0));
    }

    private static async Task<Binding?> ReadBindingAsync(NpgsqlConnection connection, Guid ownerUserId, Guid bindingId,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            SELECT b.channel_mode, agent.name, b.conversation_id, rt.bot_id, a.id, a.state_namespace, b.native_scope_id,
                   b.native_conversation_id, agent.pronouns
            FROM channel_bindings b
            JOIN channel_accounts a ON a.id=b.account_id
            JOIN agents agent ON agent.id=b.agent_id AND agent.owner_user_id=b.owner_user_id
            LEFT JOIN channel_account_runtime rt ON rt.account_id=b.account_id
            WHERE b.id=@binding AND b.owner_user_id=@owner AND b.multi_user AND a.type='cloak';
            """, connection);
        command.Parameters.AddWithValue("binding", bindingId);
        command.Parameters.AddWithValue("owner", ownerUserId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new(reader.GetString(0), reader.GetString(1), reader.GetGuid(2), reader.IsDBNull(3) ? null : reader.GetString(3),
                AudienceRoster.Room(reader.GetString(0), reader.GetGuid(4), reader.GetGuid(5), reader.IsDBNull(6) ? null : reader.GetString(6),
                    reader.GetString(7)), reader.GetFieldValue<string[]>(8))
            : null;
    }

    // The binding's decided, unscored (or scored with a live decision that no longer holds: InsertAsync), undeleted human
    // messages of the last day (a deleted admitted message keeps only the
    // deletion marker, never scored), and older ones edited in the last day (the edit retired their score), oldest first,
    // with the conversation each belongs to (its own when it still exists, else the binding's). The edited ones are found by
    // their applied edits (the owner's day of mutations, by the retention index), so the read stays bounded by the day's
    // rows, never the binding's whole history.
    private async Task<List<Pending>> ReadPendingAsync(NpgsqlConnection connection, Guid ownerUserId, Guid bindingId, Binding binding,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            SELECT e.id, e.native_user_id, e.content, COALESCE(e.occurred_at, e.created_at),
                   COALESCE((SELECT c.id FROM conversations c WHERE c.id=e.conversation_id AND c.owner_user_id=e.owner_user_id), @conversation),
                   e.status='admitted', e.disposition_detail, e.turn_revision,
                   @bot IS NOT NULL AND e.channel_mode='text' AND (
                       replace(lower(e.native_reply_user_id), '-', '') = replace(lower(@bot), '-', '')
                       OR EXISTS (SELECT 1 FROM jsonb_array_elements(e.native_mentions) m
                                  WHERE m->>'Kind'='user' AND replace(lower(m->>'NativeId'), '-', '') = replace(lower(@bot), '-', '')))
            FROM channel_inbound_events e
            WHERE e.binding_id=@binding AND e.owner_user_id=@owner AND e.kind='message'
              AND e.id IN (
                  SELECT recent.id FROM channel_inbound_events recent
                  WHERE recent.binding_id=@binding AND recent.owner_user_id=@owner AND recent.kind='message' AND recent.created_at >= @since
                  UNION
                  SELECT m.source_event_id FROM channel_message_mutations m
                  WHERE m.owner_user_id=@owner AND m.status='applied' AND m.kind='edit' AND m.created_at >= @since
                    AND m.source_event_id IS NOT NULL)
              AND e.content IS NOT NULL AND e.disposition IS DISTINCT FROM 'message_deleted'
              AND (e.status='admitted' OR (e.status='ignored' AND e.disposition='agent_name_not_present'))
              AND NOT EXISTS (SELECT 1 FROM channel_addressee_scores s WHERE s.event_id=e.id
                  AND (s.live_decision='respond') = (e.status='admitted')
                  AND (s.live_reason='audience') = (e.status='admitted' AND e.disposition_detail IS NOT DISTINCT FROM 'audience'))
            ORDER BY e.created_at, e.id
            LIMIT @limit;
            """, connection);
        command.Parameters.AddWithValue("binding", bindingId);
        command.Parameters.AddWithValue("owner", ownerUserId);
        command.Parameters.Add("bot", NpgsqlDbType.Text).Value = (object?)binding.BotId ?? DBNull.Value;
        command.Parameters.AddWithValue("conversation", binding.ConversationId);
        command.Parameters.AddWithValue("since", clock.GetUtcNow().UtcDateTime - Lookback);
        command.Parameters.AddWithValue("limit", BatchSize);
        var pending = new List<Pending>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            pending.Add(new(reader.GetGuid(0), reader.GetString(1), reader.GetString(2), reader.GetDateTime(3),
                reader.GetGuid(4), reader.GetBoolean(5), reader.IsDBNull(6) ? null : reader.GetString(6),
                reader.GetBoolean(8), reader.GetInt32(7)));
        return pending;
    }

    /// <summary>
    /// The scene of one line (<paramref name="eventId"/>): its people (<see cref="AudienceRoster.ReadHumansAsync"/>) and the
    /// lines before it.
    /// </summary>
    internal static async Task<ShadowScene> ReadSceneAsync(NpgsqlConnection connection, AudienceRoster roster, Guid ownerUserId,
        Guid bindingId, Binding binding, Guid eventId, string nativeUserId, string content, DateTime at, CancellationToken cancellationToken)
    {
        var (humans, source, crowd) = await roster.ReadHumansAsync(connection, ownerUserId, bindingId, binding, nativeUserId, at,
            cancellationToken);
        // The window's lines: humans' admitted and unaddressed messages and the agent's replies, each reply with the human
        // whose message started its run.
        var window = ChannelAddresseeRequests.HistoryWindow(binding.ChannelMode);
        var earlier = new List<ShadowLine>();
        ShadowReply? lastReply = null;
        // Voice: a reply whose audio started before the line, played or still playing (scoring follows the line's decision
        // within seconds, often while the reply still plays); one still playing has not ended, so it ends at the line. One
        // whose playback was lost (indeterminate by recovery, no completion) ended at the latest when recovery settled it.
        var replies = binding.ChannelMode == "voice"
            ? """
              SELECT COALESCE(o.first_audio_at, o.completed_at),
                     COALESCE(o.completed_at, CASE WHEN o.status='indeterminate' THEN LEAST(o.updated_at, @at) END, @at),
                     o.content, origin.native_user_id
              FROM channel_voice_outbox o
              LEFT JOIN runs r ON r.id=o.source_run_id AND r.owner_user_id=o.owner_user_id
              LEFT JOIN channel_inbound_events origin ON origin.id=COALESCE(r.channel_origin_event_id, o.source_event_id)
                AND origin.owner_user_id=o.owner_user_id
              WHERE o.binding_id=@binding AND o.owner_user_id=@owner AND o.source_run_id IS NOT NULL
                AND (o.status='played' AND o.completed_at IS NOT NULL OR o.status IN ('playing', 'indeterminate') AND o.first_audio_at IS NOT NULL)
                AND o.created_at >= @from - interval '10 minutes' AND o.created_at < @at
                AND COALESCE(o.first_audio_at, o.completed_at) < @at
              ORDER BY 1 DESC LIMIT 8
              """
            : """
              SELECT o.dispatched_at, o.dispatched_at, o.content, origin.native_user_id
              FROM channel_inbound_events source
              JOIN channel_outbox o ON o.source_event_id=source.id AND o.owner_user_id=source.owner_user_id
              LEFT JOIN runs r ON r.id=o.source_run_id AND r.owner_user_id=o.owner_user_id
              LEFT JOIN channel_inbound_events origin ON origin.id=COALESCE(r.channel_origin_event_id, o.source_event_id)
                AND origin.owner_user_id=o.owner_user_id
              WHERE source.binding_id=@binding AND source.owner_user_id=@owner AND source.kind='message'
                AND source.created_at >= @from - interval '1 hour' AND source.created_at < @at
                AND o.status='sent' AND o.source_run_id IS NOT NULL AND o.dispatched_at IS NOT NULL AND o.dispatched_at < @at
              ORDER BY 1 DESC LIMIT 8
              """;
        await using (var command = new NpgsqlCommand($"""
            SELECT COALESCE(e.occurred_at, e.created_at), e.native_user_id, e.content
            FROM channel_inbound_events e
            WHERE e.binding_id=@binding AND e.owner_user_id=@owner AND e.kind='message' AND e.id<>@event
              AND e.content IS NOT NULL AND e.disposition IS DISTINCT FROM 'message_deleted'
              AND (e.status='admitted' OR (e.status='ignored' AND e.disposition='agent_name_not_present'))
              AND e.created_at >= @from - interval '10 minutes' AND e.created_at < @at + interval '10 minutes'
              AND COALESCE(e.occurred_at, e.created_at) >= @from AND COALESCE(e.occurred_at, e.created_at) < @at
            ORDER BY 1 DESC LIMIT 16;
            {replies};
            """, connection))
        {
            command.Parameters.AddWithValue("binding", bindingId);
            command.Parameters.AddWithValue("owner", ownerUserId);
            command.Parameters.AddWithValue("event", eventId);
            command.Parameters.AddWithValue("at", NpgsqlDbType.TimestampTz, at);
            command.Parameters.AddWithValue("from", NpgsqlDbType.TimestampTz, at - window);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                earlier.Add(new(reader.GetDateTime(0), reader.GetString(1), reader.GetString(2)));
            await reader.NextResultAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var trigger = reader.IsDBNull(3) ? null : reader.GetString(3);
                earlier.Add(new(reader.GetDateTime(0), null, reader.GetString(2), trigger));
                lastReply ??= new(trigger, reader.GetDateTime(1), reader.GetDateTime(0), ShadowReply.AsksQuestion(reader.GetString(2)));
            }
        }
        return new(binding.ChannelMode, binding.AgentName, nativeUserId, content, at, humans, earlier, lastReply, source, crowd, binding.AgentPronouns);
    }

    /// <summary>
    /// One line's score row; the first row of an event stays, unless its live decision no longer holds (it was written
    /// while the message waited, and the message was then decided otherwise: respond against ignore, or admitted by the
    /// Audience threshold or not), which this row replaces. Written only while the event still holds the scored text at
    /// the scored turn revision (<paramref name="turnRevision"/>), its row locked until the commit: a message deleted, edited
    /// or pruned while it was scored gets no row, and one changed after the insert retires it (<see
    /// cref="ChannelAddresseeScores.RetireSql"/>). False when nothing was written.
    /// </summary>
    internal static async Task<bool> InsertAsync(NpgsqlConnection connection, Guid ownerUserId, Guid bindingId, Binding binding, Guid eventId,
        int turnRevision, Guid conversationId, DateTime at, ShadowScene scene, AudienceRequest request, AudienceAnswer? answer, double? latency,
        ShadowDecisions decisions, string? error, CancellationToken cancellationToken)
    {
        string? people = null;
        if (answer is not null)
            people = JsonSerializer.Serialize(request.Present.Select((card, index) => new
            {
                label = card.Label,
                isAgent = card.Id == ChannelAddresseeRequests.AgentId,
                probability = answer.Probabilities[index],
            }));
        await using var command = new NpgsqlCommand("""
            INSERT INTO channel_addressee_scores (event_id, owner_user_id, binding_id, conversation_id, channel_mode, occurred_at,
                release, latency_ms, agent_probability, unclear, to_group, people, live_decision, live_reason, legacy_decision,
                shadow_decision, shadow_reason, history_lines, error, roster_source, present_count, active_speakers, crowded)
            SELECT @event, @owner, @binding, @conversation, @mode, @at, @release, @latency, @agent, @unclear, @group, @people::jsonb,
                @live, @live_reason, @legacy, @shadow, @shadow_reason, @history, @error, @roster, @present, @speakers, @crowded
            FROM channel_inbound_events e
            WHERE e.id=@event AND e.owner_user_id=@owner AND e.content=@text AND e.turn_revision=@revision
            FOR SHARE OF e
            ON CONFLICT (event_id) DO UPDATE SET scored_at=clock_timestamp(), binding_id=EXCLUDED.binding_id,
                conversation_id=EXCLUDED.conversation_id, occurred_at=EXCLUDED.occurred_at, release=EXCLUDED.release,
                latency_ms=EXCLUDED.latency_ms, agent_probability=EXCLUDED.agent_probability, unclear=EXCLUDED.unclear,
                to_group=EXCLUDED.to_group, people=EXCLUDED.people, live_decision=EXCLUDED.live_decision,
                live_reason=EXCLUDED.live_reason, legacy_decision=EXCLUDED.legacy_decision,
                shadow_decision=EXCLUDED.shadow_decision, shadow_reason=EXCLUDED.shadow_reason,
                history_lines=EXCLUDED.history_lines, error=EXCLUDED.error, roster_source=EXCLUDED.roster_source,
                present_count=EXCLUDED.present_count, active_speakers=EXCLUDED.active_speakers, crowded=EXCLUDED.crowded
            WHERE channel_addressee_scores.live_decision <> EXCLUDED.live_decision
                OR (channel_addressee_scores.live_reason = 'audience') <> (EXCLUDED.live_reason = 'audience');
            """, connection);
        command.Parameters.AddWithValue("event", eventId);
        command.Parameters.AddWithValue("text", scene.Text);
        command.Parameters.AddWithValue("revision", turnRevision);
        command.Parameters.AddWithValue("owner", ownerUserId);
        command.Parameters.AddWithValue("binding", bindingId);
        command.Parameters.AddWithValue("conversation", conversationId);
        command.Parameters.AddWithValue("mode", binding.ChannelMode);
        command.Parameters.AddWithValue("at", NpgsqlDbType.TimestampTz, at);
        command.Parameters.AddWithValue("release", AudienceModel.Release);
        command.Parameters.Add("latency", NpgsqlDbType.Real).Value = latency is { } ms ? (float)ms : DBNull.Value;
        command.Parameters.Add("agent", NpgsqlDbType.Double).Value = answer is null ? DBNull.Value : answer.Probabilities[0];
        command.Parameters.Add("unclear", NpgsqlDbType.Double).Value = answer is null ? DBNull.Value : answer.Unclear;
        command.Parameters.Add("group", NpgsqlDbType.Double).Value = answer is null ? DBNull.Value : answer.ToGroup;
        command.Parameters.Add("people", NpgsqlDbType.Text).Value = (object?)people ?? DBNull.Value;
        command.Parameters.AddWithValue("live", decisions.Live);
        command.Parameters.AddWithValue("live_reason", decisions.LiveReason);
        command.Parameters.AddWithValue("legacy", decisions.Legacy);
        command.Parameters.Add("shadow", NpgsqlDbType.Text).Value = (object?)decisions.Shadow ?? DBNull.Value;
        command.Parameters.Add("shadow_reason", NpgsqlDbType.Text).Value = (object?)decisions.ShadowReason ?? DBNull.Value;
        command.Parameters.AddWithValue("history", (short)request.History.Count);
        command.Parameters.Add("error", NpgsqlDbType.Text).Value = (object?)error ?? DBNull.Value;
        var crowd = scene.CrowdOrNone;
        command.Parameters.AddWithValue("roster", scene.RosterSource);
        command.Parameters.Add("present", NpgsqlDbType.Integer).Value = crowd.Present is { } present ? present : DBNull.Value;
        command.Parameters.AddWithValue("speakers", crowd.Speakers);
        command.Parameters.AddWithValue("crowded", crowd.Crowded);
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }
}
