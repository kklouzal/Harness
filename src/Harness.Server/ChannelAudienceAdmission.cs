using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Text.Json.Serialization;
using Npgsql;

/// <summary>
/// An <c>audienceThreshold</c> request field that tells omitted (keep it) from null (off). Absent, the default value has
/// <see cref="Set"/> false; present, the converter runs, including for JSON null.
/// </summary>
[JsonConverter(typeof(AudienceThresholdFieldConverter))]
internal readonly record struct AudienceThresholdField(bool Set, double? Value);

internal sealed class AudienceThresholdFieldConverter : JsonConverter<AudienceThresholdField>
{
    public override bool HandleNull => true;

    public override AudienceThresholdField Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        reader.TokenType == JsonTokenType.Null ? new(true, null)
        : reader.TokenType == JsonTokenType.Number && reader.TryGetDouble(out var value) ? new(true, value)
        : throw new JsonException(ChannelAudienceAdmission.RangeError);

    public override void Write(Utf8JsonWriter writer, AudienceThresholdField value, JsonSerializerOptions options)
    {
        if (value.Value is { } threshold) writer.WriteNumberValue(threshold);
        else writer.WriteNullValue();
    }
}

/// <summary>
/// The Audience model for live admission (<see cref="ChannelAudienceAdmission"/>): answers only while the process's model is
/// loaded, never waiting for a load (a missing model starts one in the background). Tests replace it.
/// </summary>
internal interface IAudienceLiveModel
{
    /// <summary>Null when <see cref="Answer"/> can run now, else why it cannot (loading, or the load failed).</summary>
    string? Unavailable();

    AudienceAnswer Answer(AudienceRequest request);
}

internal sealed class AudienceLiveModel(AudienceModelHost models, ILogger<AudienceLiveModel> logger) : IAudienceLiveModel
{
    private int _loading;
    private string? _reported;

    public string? Unavailable()
    {
        if (models.Current is not null) return null;
        if (Interlocked.CompareExchange(ref _loading, 1, 0) == 0)
            _ = Task.Run(() =>
            {
                try
                {
                    // A failed load is retried after AudienceModelHost.RetryAfter; until then each attempt returns its error, told once.
                    var (_, error) = models.Get();
                    if (error is not null && error != Interlocked.Exchange(ref _reported, error) && logger.IsEnabled(LogLevel.Warning))
                        logger.LogWarning("The Audience model could not be loaded for live admission: {Error}", error);
                }
                catch (Exception exception)
                {
                    if (logger.IsEnabled(LogLevel.Error)) logger.LogError(exception, "Loading the Audience model failed");
                }
                finally { Volatile.Write(ref _loading, 0); }
            });
        // A failed load names its failure (retried in the background after RetryAfter); otherwise it is still loading.
        return models.LastError ?? "model_unavailable: the model is not loaded yet";
    }

    public AudienceAnswer Answer(AudienceRequest request) =>
        (models.Current ?? throw new InvalidOperationException("The Audience model is not loaded.")).Answer(request);
}

/// <summary>
/// A binding's Audience threshold (docs/channels.md "Audience threshold", <c>channel_bindings.audience_threshold</c>): on a
/// multi-user group binding with "Only respond when named", a message that does not otherwise address the agent (no name
/// call, bot mention or reply to the bot) is scored by the Audience model before admission decides, and it addresses the
/// agent when the agent is the model's top person with a probability at or above the threshold (live reason
/// <see cref="LiveReason"/>). The score is the background worker's (<see cref="ChannelAddresseeShadowWorker"/>): the same
/// scene and request, with the live decision written to the same row, so the worker does not score that message again.
/// <para>
/// Bounded: the scene read and the model together get <see cref="Timeout"/>; a model that is not loaded, busy (at most
/// <see cref="MaxInferences"/> live inferences, a timed-out one included until it ends), failing or late leaves the
/// message to the name rule at once, with the error on its row. Live inference never waits behind the shadow worker's
/// queue: it calls the shared, thread-safe model directly on its own thread pool work item.
/// </para>
/// </summary>
internal sealed class ChannelAudienceAdmission(
    IConfiguration configuration,
    IAudienceLiveModel model,
    UserNotificationBroadcaster notifications,
    TimeProvider clock,
    ILogger<ChannelAudienceAdmission> logger,
    AudienceRoster roster,
    VoiceSidechatAdmission? sidechat = null)
{
    internal const string LiveReason = "audience";
    internal const string RangeError = "The Audience threshold must be greater than 0 and at most 1 (a share: 0.98 is 98%), or null to turn it off.";
    internal const string MultiUserOnlyError = "An Audience threshold is available only on a multi-user binding.";
    internal const int MaxInferences = 2;
    internal static readonly TimeSpan DefaultTimeout = TimeSpan.FromMilliseconds(500);

    // Schema 36: the binding's threshold (multi-user bindings only) and the live reason it gives a score row. (Its trigger
    // retiring an edited message's score is schema 38's ChannelAddresseeScores.RetireSql.)
    internal const string SchemaSql = """
        ALTER TABLE channel_bindings ADD COLUMN IF NOT EXISTS audience_threshold double precision;
        DO $audience_threshold$ BEGIN
            ALTER TABLE channel_bindings ADD CONSTRAINT channel_bindings_audience_threshold_check
                CHECK (audience_threshold IS NULL OR (multi_user AND audience_threshold > 0 AND audience_threshold <= 1));
        EXCEPTION WHEN duplicate_object THEN NULL;
        END $audience_threshold$;
        DO $audience_live_reason$ BEGIN
            IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conrelid='channel_addressee_scores'::regclass
                AND conname='channel_addressee_scores_live_reason_check' AND pg_get_constraintdef(oid) LIKE '%audience%') THEN
                ALTER TABLE channel_addressee_scores DROP CONSTRAINT IF EXISTS channel_addressee_scores_live_reason_check;
                ALTER TABLE channel_addressee_scores ADD CONSTRAINT channel_addressee_scores_live_reason_check
                    CHECK (live_reason IN ('call', 'mention', 'native', 'always', 'audience', 'none'));
            END IF;
        END $audience_live_reason$;
        """;

    // Schema 39: an event admitted (or waiting to be) because the threshold alone addressed it says so
    // (channel_inbound_events.disposition_detail = 'audience'), so a score written after admission, such as an edited
    // admitted message's new one, keeps the reason. Rows the threshold answered before schema 39 give their events it.
    internal const string AdmittedDetailSql = """
        DO $audience_detail$ BEGIN
            IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conrelid='channel_inbound_events'::regclass
                AND conname='channel_inbound_events_disposition_detail_check' AND pg_get_constraintdef(oid) LIKE '%audience%') THEN
                ALTER TABLE channel_inbound_events DROP CONSTRAINT IF EXISTS channel_inbound_events_disposition_detail_check;
                ALTER TABLE channel_inbound_events ADD CONSTRAINT channel_inbound_events_disposition_detail_check
                    CHECK (disposition_detail IS NULL OR disposition_detail IN ('name_mentioned', 'audience'));
                UPDATE channel_inbound_events e SET disposition_detail='audience'
                FROM channel_addressee_scores s
                WHERE s.event_id=e.id AND s.live_decision='respond' AND s.live_reason='audience' AND e.disposition_detail IS NULL
                    AND e.status IN ('received', 'processing', 'admitted');
            END IF;
        END $audience_detail$;
        """;

    private readonly string _connectionString = configuration.GetConnectionString("Postgres")
        ?? throw new InvalidOperationException("Required configuration 'ConnectionStrings:Postgres' is missing or empty.");
    private readonly bool _enabled = IsEnabled(configuration);
    private readonly UserNotificationBroadcaster _notifications = notifications;
    private readonly ILogger<ChannelAudienceAdmission> _logger = logger;
    private readonly ConcurrentDictionary<Guid, byte> _scoring = new();
    private readonly SemaphoreSlim _inferences = new(MaxInferences, MaxInferences);

    /// <summary>The bound on one live score (scene read and model), <c>Channels:Audience:LiveTimeoutMilliseconds</c> (1 to 5000).</summary>
    internal TimeSpan Timeout { get; } = configuration["Channels:Audience:LiveTimeoutMilliseconds"] is { } raw
        ? int.TryParse(raw, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var ms) && ms is >= 1 and <= 5_000
            ? TimeSpan.FromMilliseconds(ms) : throw new InvalidOperationException("Channels:Audience:LiveTimeoutMilliseconds must be between 1 and 5000.")
        : DefaultTimeout;

    /// <summary>Whether the message is being scored live now: its row is written when its admission is decided.</summary>
    internal bool IsScoring(Guid eventId) => _scoring.ContainsKey(eventId);

    internal static bool IsEnabled(IConfiguration configuration) => configuration["Channels:Audience:Enabled"] is not { } enabled
        || (bool.TryParse(enabled, out var value) ? value : throw new InvalidOperationException("Channels:Audience:Enabled must be true or false."));

    internal bool SelectsSidechat(Guid bindingId, ChannelInboundReceipt receipt, double? threshold) =>
        sidechat?.Selects(bindingId, receipt, threshold) == true;

    // Only the admission worker's wait states attest that the source was addressed. An edit can
    // leave an older detail on the event, and a diagnostic score can predate the wait decision.
    internal static string? RecordedWakeReason(string? disposition, string? detail) =>
        disposition is ("waiting_for_active_run" or "waiting_for_steering_boundary" or "waiting_for_conversation_compaction"
            or "waiting_for_conversation_wake") && detail is (LiveReason or VoiceSidechatAdmission.LiveReason) ? detail : null;

    /// <summary>
    /// The verdict for a claimed message before admission decides, or null when the binding's threshold does not apply
    /// (no threshold, the name requirement off, the message addresses the agent anyway, a command or an answer). A
    /// message already scored live (a requeued one) keeps its first score and is not scored again: a recorded
    /// <see cref="LiveReason"/> decision stands, and any other (it passed for a reason that may no longer hold, such as a
    /// pending question since answered) is decided again by the current threshold from the stored score. An edit retires
    /// the score (<see cref="ChannelAddresseeScores.RetireSql"/>), so an edited message is scored again with its new text.
    /// Dispose the verdict once the message is finished.
    /// </summary>
    internal async Task<Verdict?> ScoreAsync(ChannelInboundReceipt receipt, Guid conversationId, CancellationToken cancellationToken)
    {
        // The claim tells whether the binding has a threshold, so a binding without one costs no read here.
        if (!_enabled || !receipt.AudienceThreshold || receipt.Kind != "message" || receipt.ConversationKind != "group" || receipt.BindingId is not { } bindingId
            || receipt.QuestionId is not null || receipt.Content is null
            || receipt.ChannelMode == "text" && CommandNames.TryParseInvocation(receipt.Content, out _, out _))
            return null;
        Candidate? candidate;
        await using (var ownerDb = await OwnerDb.ScopeAsync(_connectionString, receipt.OwnerUserId, cancellationToken))
            candidate = await ReadCandidateAsync(ownerDb.Connection, receipt, bindingId, cancellationToken);
        if (candidate is null) return null;
        var selectsSidechat = SelectsSidechat(bindingId, receipt, candidate.Threshold);
        var binding = new ChannelAddresseeShadowWorker.Binding(receipt.ChannelMode, candidate.AgentName, conversationId, candidate.BotId,
            candidate.Room, candidate.AgentGender);
        var addressed = receipt.ChannelMode == "text"
            ? ChannelAddressedTurns.Addresses(receipt with { Content = candidate.Content }, candidate.AgentName, candidate.BotId)
            : ChannelAgentNameMatcher.Classify(candidate.Content, candidate.AgentName, speech: true) == ChannelNameUse.Called;
        if (addressed) return null;
        // Switching scorers affects fresh turns. An unchanged voice turn already waiting on an accepted wake keeps
        // that decision and reason, regardless of whether its diagnostic score was saved.
        if (VoiceSidechatAdmission.Supports(receipt) && candidate.RecordedReason is { } recordedReason
            && (selectsSidechat || recordedReason == VoiceSidechatAdmission.LiveReason))
            return new(this, receipt, bindingId, binding, candidate, true, null, null, null, null, null,
                Registered: false, RecordedReason: recordedReason);
        // A requeued message (it waited for a busy conversation) keeps a threshold decision its row records, even when the
        // threshold changed meanwhile. A row that says it passed for another reason (a pending question) records a
        // condition of the conversation, which admission checks again: the threshold then applies to the stored score as
        // it would have at the first claim. A row whose decision does not hold is rewritten by the shadow worker.
        if (!selectsSidechat && candidate.ScoredReason is { } scored)
            return new(this, receipt, bindingId, binding, candidate,
                scored == LiveReason || await StoredAdmitsAsync(receipt, bindingId, binding, candidate, cancellationToken),
                null, null, null, null, null, Registered: false);

        // Another claim of the same message (a lease recovered while the first still runs) is scoring it: this one
        // leaves it to the name rule and writes nothing.
        if (!_scoring.TryAdd(receipt.Id, 0))
            return new(this, receipt, bindingId, binding, candidate, false, null, null, null, null, null, Registered: false,
                Sidechat: selectsSidechat ? new(false, "busy") : null);
        try
        {
            if (selectsSidechat)
            {
                var result = await sidechat!.DecideAsync(receipt, bindingId, binding, candidate.Content, candidate.At, Timeout, cancellationToken);
                return new(this, receipt, bindingId, binding, candidate, result.Admits, null, null, null, null, null,
                    Registered: true, Sidechat: result);
            }
            var (scene, request, answer, latency, error) = await AnswerAsync(receipt, bindingId, binding, candidate, cancellationToken);
            var admits = answer is not null && scene is not null
                && Admits(scene, answer.Probabilities[0], answer.Probabilities.Skip(1).All(other => other <= answer.Probabilities[0]), candidate.Threshold);
            if (error is not null && _logger.IsEnabled(LogLevel.Warning))
                _logger.LogWarning("Audience live scoring of channel event {EventId} failed; the name rule decides: {Error}", receipt.Id, error);
            return new(this, receipt, bindingId, binding, candidate, admits, scene, request, answer, latency, error, Registered: true);
        }
        catch
        {
            _scoring.TryRemove(receipt.Id, out _);
            throw;
        }
    }

    /// <summary>How soon after the agent's question its answer must come to pass without the threshold (<see cref="Admits"/>).</summary>
    internal static readonly TimeSpan AnswerWindow = TimeSpan.FromSeconds(10);

    // The listener addressed ("you"); contractions ("you're") match at the apostrophe's word boundary. The agent spoken
    // about in the third person is its gender's words (AgentGender.Mentioned: "she said", "ask her" for female, as round 35
    // measured; round 36 made them the agent's setting, since a gender-neutral list measured worse).
    private static readonly Regex SecondPerson = new(@"\b(you|your|yours|yourself|ya)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>
    /// Whether the threshold addresses a scored message to the agent (docs/channels.md "Audience threshold"; measured in
    /// review/feature-audit-20261111/audience-r35.md). Never in a crowded room (the model was evaluated with at most 8
    /// people); in voice (the only mode measured) never for a line that speaks of her in the third person (by her gender,
    /// <see cref="AgentGender.ThirdPersonWords"/>; not set, no such line) without a "you",
    /// nor for one that ended while her reply was still playing (reactions to her answer, mostly to the others). Otherwise: the agent is the
    /// top person (ties go to her) with P(agent) at or above the threshold; or, in voice, the line answers her question:
    /// her last reply went to this speaker, ended with "?" at most <see cref="AnswerWindow"/> before the line, and no one
    /// else spoke since it began.
    /// </summary>
    internal static bool Admits(ShadowScene scene, double agentProbability, bool agentTop, double threshold)
    {
        if (scene.CrowdOrNone.Crowded) return false;
        var voice = scene.ChannelMode == "voice";
        if (voice && AgentGender.Mentioned(scene.Text, scene.AgentGender) && !SecondPerson.IsMatch(scene.Text)) return false;
        var reply = voice ? scene.LastReply : null;
        if (reply is not null && reply.EndedAt >= scene.At) return false;
        if (agentTop && agentProbability >= threshold) return true;
        return reply is { AskedQuestion: true } && reply.TriggeredBy == scene.SpeakerNativeUserId && scene.At - reply.EndedAt <= AnswerWindow
            && !scene.Earlier.Any(line => line.NativeUserId is { } other && other != scene.SpeakerNativeUserId
                && line.At > (reply.StartedAt ?? reply.EndedAt) && line.At < scene.At);
    }

    // A message scored on an earlier claim for a reason that may no longer hold (a pending question since answered): the
    // threshold decides from the stored score, with the scene read again (bounded like a live score; unreadable: the name
    // rule decides).
    private async Task<bool> StoredAdmitsAsync(ChannelInboundReceipt receipt, Guid bindingId, ChannelAddresseeShadowWorker.Binding binding,
        Candidate candidate, CancellationToken cancellationToken)
    {
        if (candidate.StoredAgentProbability is not { } probability) return false;
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        bounded.CancelAfter(Timeout);
        try
        {
            await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, receipt.OwnerUserId, bounded.Token);
            var scene = await ChannelAddresseeShadowWorker.ReadSceneAsync(ownerDb.Connection, roster, receipt.OwnerUserId, bindingId, binding,
                receipt.Id, receipt.NativeUserId, candidate.Content, candidate.At, bounded.Token);
            return Admits(scene with { Crowd = scene.CrowdOrNone with { Crowded = candidate.StoredCrowded } }, probability,
                candidate.StoredAgentTop, candidate.Threshold);
        }
        catch (Exception exception) when (exception is NpgsqlException or TimeoutException
            || exception is OperationCanceledException && bounded.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            if (_logger.IsEnabled(LogLevel.Warning))
                _logger.LogWarning(exception, "The scene of channel event {EventId} could not be read again; the name rule decides", receipt.Id);
            return false;
        }
    }

    private async Task<(ShadowScene? Scene, AudienceRequest? Request, AudienceAnswer? Answer, double? Latency, string? Error)> AnswerAsync(
        ChannelInboundReceipt receipt, Guid bindingId, ChannelAddresseeShadowWorker.Binding binding, Candidate candidate,
        CancellationToken cancellationToken)
    {
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        bounded.CancelAfter(Timeout);
        ShadowScene? scene = null;
        AudienceRequest? request = null;
        try
        {
            await using (var ownerDb = await OwnerDb.ScopeAsync(_connectionString, receipt.OwnerUserId, bounded.Token))
                scene = await ChannelAddresseeShadowWorker.ReadSceneAsync(ownerDb.Connection, roster, receipt.OwnerUserId, bindingId, binding,
                    receipt.Id, receipt.NativeUserId, candidate.Content, candidate.At, bounded.Token);
            request = ChannelAddresseeRequests.Build(scene);
            if (request.Text.Length == 0) return (scene, request, null, null, "empty_text");
            if (model.Unavailable() is { } unavailable) return (scene, request, null, null, unavailable);
            if (!_inferences.Wait(0)) return (scene, request, null, null, "busy: earlier live scores are still running");
            // The row's latency is the model's, as the shadow worker records it; the bound covers the scene read too.
            var started = clock.GetTimestamp();
            var inference = Task.Run(() => model.Answer(request), CancellationToken.None);
            // The slot is held until the inference itself ends, a late one included, so late work stays bounded.
            _ = inference.ContinueWith(_ => _inferences.Release(), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
            var answer = await inference.WaitAsync(bounded.Token);
            return (scene, request, answer, clock.GetElapsedTime(started).TotalMilliseconds, null);
        }
        catch (OperationCanceledException) when (bounded.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            return (scene, request, null, null, $"timeout: no answer within {Timeout.TotalMilliseconds:0} ms");
        }
        catch (Exception exception) when (exception is NpgsqlException or TimeoutException)
        {
            return (scene, request, null, null, TextBounds.BoundDiagnostic($"scene_unavailable: {exception.Message}", 1_000));
        }
        // Any failure of the model on this one line (the runtime's, the tokenizer's or feature builder's) is its error row.
        catch (Exception exception) when (exception is not OperationCanceledException && request is not null)
        {
            return (scene, request, null, null, TextBounds.BoundDiagnostic($"inference_failed: {exception.GetType().Name}: {exception.Message}", 1_000));
        }
    }

    /// <param name="ScoredReason">The live reason of the message's score row when it has one (scored by an earlier claim).</param>
    /// <param name="StoredAgentProbability">That row's P(agent), null when it has none (an error row) or no row.</param>
    /// <param name="StoredAgentTop">Whether no other person of that row was more likely than the agent.</param>
    /// <param name="StoredCrowded">Whether that row's room was crowded (as scored then).</param>
    internal sealed record Candidate(string AgentName, string? BotId, double Threshold, string Content, DateTime At, string? ScoredReason,
        double? StoredAgentProbability, bool StoredAgentTop, bool StoredCrowded, ChannelVoiceRoom? Room, string? AgentGender,
        string? RecordedReason);

    // The binding's threshold where it applies, the agent's name and gender, the bot, and the claimed message as stored with its score
    // when it has one. A plain read: admission takes the verdict only while the locked binding still has a threshold, and
    // refuses a source edited since the claim (its turn revision).
    private static async Task<Candidate?> ReadCandidateAsync(NpgsqlConnection connection, ChannelInboundReceipt receipt, Guid bindingId,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            SELECT agent.name, rt.bot_id, b.audience_threshold, e.content, COALESCE(e.occurred_at, e.created_at),
                   s.live_reason, a.id, a.state_namespace, b.native_scope_id, b.native_conversation_id,
                   s.agent_probability,
                   s.people IS NOT NULL AND NOT EXISTS (
                       SELECT 1 FROM jsonb_array_elements(s.people) person
                       WHERE NOT (person->>'isAgent')::boolean AND (person->>'probability')::double precision > s.agent_probability),
                   COALESCE(s.crowded, true), agent.gender, e.disposition, e.disposition_detail
            FROM channel_bindings b
            JOIN channel_accounts a ON a.id=b.account_id
            JOIN agents agent ON agent.id=b.agent_id AND agent.owner_user_id=b.owner_user_id
            LEFT JOIN channel_account_runtime rt ON rt.account_id=b.account_id
            JOIN channel_inbound_events e ON e.id=@event AND e.owner_user_id=b.owner_user_id AND e.content IS NOT NULL
            LEFT JOIN channel_addressee_scores s ON s.event_id=e.id
            WHERE b.id=@binding AND b.owner_user_id=@owner AND b.multi_user AND b.require_agent_name
              AND b.audience_threshold IS NOT NULL AND b.channel_mode=@mode;
            """, connection);
        command.Parameters.AddWithValue("binding", bindingId);
        command.Parameters.AddWithValue("owner", receipt.OwnerUserId);
        command.Parameters.AddWithValue("event", receipt.Id);
        command.Parameters.AddWithValue("mode", receipt.ChannelMode);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        return new(reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1), reader.GetDouble(2), reader.GetString(3),
            reader.GetDateTime(4), reader.IsDBNull(5) ? null : reader.GetString(5), reader.IsDBNull(10) ? null : reader.GetDouble(10),
            !reader.IsDBNull(11) && reader.GetBoolean(11), reader.GetBoolean(12),
            AudienceRoster.Room(receipt.ChannelMode, reader.GetGuid(6), reader.GetGuid(7), reader.IsDBNull(8) ? null : reader.GetString(8),
                reader.GetString(9)), reader.IsDBNull(13) ? null : reader.GetString(13),
            RecordedWakeReason(reader.IsDBNull(14) ? null : reader.GetString(14), reader.IsDBNull(15) ? null : reader.GetString(15)));
    }

    /// <summary>
    /// One message's live score. <see cref="Admits"/> tells admission whether the threshold addresses the agent;
    /// <see cref="RecordAsync"/> writes the score row with the decision admission took (once).
    /// </summary>
    internal sealed record Verdict(
        ChannelAudienceAdmission Owner, ChannelInboundReceipt Receipt, Guid BindingId, ChannelAddresseeShadowWorker.Binding Binding,
        Candidate Message, bool Admits, ShadowScene? Scene, AudienceRequest? Request, AudienceAnswer? Answer, double? Latency,
        string? Error, bool Registered, VoiceSidechatResult? Sidechat = null, string? RecordedReason = null) : IDisposable
    {
        private int _recorded;

        /// <summary>
        /// The row for the decision admission took: responded (<paramref name="detail"/> <see cref="LiveReason"/>: by the
        /// threshold alone; otherwise for a reason that always passes) or left unaddressed (<paramref name="detail"/>: the
        /// name was mentioned, not called). Call it only once that
        /// decision applied. A message that already had its row, or whose scene could not be read, writes nothing (the
        /// shadow worker scores the latter later), and neither does one deleted or edited since it was claimed
        /// (<see cref="ChannelAddresseeShadowWorker.InsertAsync"/>). A failed write leaves the message as decided: logged,
        /// and the shadow worker scores it.
        /// </summary>
        internal async Task RecordAsync(bool responded, string? detail, CancellationToken cancellationToken)
        {
            if (!Registered || (Sidechat is null && (Scene is null || Request is null)) || Interlocked.Exchange(ref _recorded, 1) == 1) return;
            var live = new ShadowLive(responded,
                responded ? detail == LiveReason ? LiveReason : "always" : detail == ChannelAgentNameMatcher.NameMentionedDetail ? "mention" : "none");
            try
            {
                await using var ownerDb = await OwnerDb.ScopeAsync(Owner._connectionString, Receipt.OwnerUserId, cancellationToken);
                var recorded = Sidechat is { } sidechatDecision
                    ? await VoiceSidechatScoreStore.RecordAsync(ownerDb.Connection, Receipt, sidechatDecision, responded, detail, cancellationToken)
                    : await ChannelAddresseeShadowWorker.InsertAsync(ownerDb.Connection, Receipt.OwnerUserId, BindingId, Binding, Receipt.Id,
                        Receipt.TurnRevision, Binding.ConversationId, Message.At, Scene!, Request!, Answer, Latency, live, Error, cancellationToken);
                if (!recorded)
                    return;
                await ownerDb.CommitAsync(cancellationToken);
            }
            catch (Exception exception) when (exception is NpgsqlException or TimeoutException)
            {
                if (Owner._logger.IsEnabled(LogLevel.Warning))
                    Owner._logger.LogWarning(exception, "The live model decision of channel event {EventId} was not saved",
                        Receipt.Id);
                return;
            }
            Owner._notifications.NotifyChannelChatter(Receipt.OwnerUserId, Binding.ConversationId, Receipt.Id);
        }

        /// <summary>
        /// Once the message was admitted (now, or on a later claim after it waited): the scored messages it carried as
        /// context change state in the chatter view (dormant to carried), so tell the page. Context is carried only at
        /// admission, so a message that waited announces it on the claim that admits it, whose verdict writes no row.
        /// </summary>
        internal async Task AnnounceCarriedAsync(CancellationToken cancellationToken)
        {
            try
            {
                await ChannelAddresseeShadowWorker.NotifyCarriedAsync(Owner._connectionString, Owner._notifications, Receipt.OwnerUserId,
                    [Receipt.Id], cancellationToken);
            }
            // Only the page's refresh of the carried messages is lost: the next chatter read shows them carried.
            catch (Exception exception) when (exception is NpgsqlException or TimeoutException)
            {
                if (Owner._logger.IsEnabled(LogLevel.Warning))
                    Owner._logger.LogWarning(exception, "The context carried by channel event {EventId} was not announced", Receipt.Id);
            }
        }

        public void Dispose()
        {
            if (Registered) Owner._scoring.TryRemove(Receipt.Id, out _);
        }
    }
}
