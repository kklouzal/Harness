using System.Data;
using Npgsql;


internal sealed record VoiceSidechatResult(bool Admits, string Decision, double? Score = null, double? InferenceMs = null,
    string ModelRevision = VoiceSidechatPolicy.ModelRevision);

/// <summary>
/// Scoring for enabled group bindings. The database scope ends before
/// native inference, which owns its slot until the local computation completes.
/// </summary>
internal sealed class VoiceSidechatAdmission : IAsyncDisposable
{
    private readonly VoiceSidechatModelRunner _models;
    private readonly VoiceSidechatModelSpec _continuation;
    private readonly VoiceSidechatModelSpec? _firstContact;
    private readonly string _connectionString;
    private readonly ChannelReplyRoster _roster;
    private readonly TimeProvider _clock;

    public VoiceSidechatAdmission(IConfiguration configuration, ChannelReplyRoster roster, TimeProvider clock, ILogger<VoiceSidechatAdmission> logger)
        : this(configuration, roster, clock, logger, new(VoiceSidechatPolicy.ModelRevision, VoiceSidechatPolicy.Threshold,
            () => VoiceSidechatModel.Load(Path.Combine(AppContext.BaseDirectory, "SidechatModel"))),
            new(VoiceSidechatFirstContactModel.Revision, VoiceSidechatFirstContactModel.Threshold,
                () => VoiceSidechatFirstContactModel.Load(Path.Combine(AppContext.BaseDirectory, "SidechatFirstContactModel"))))
    {
    }

    internal VoiceSidechatAdmission(IConfiguration configuration, ChannelReplyRoster roster, TimeProvider clock, ILogger<VoiceSidechatAdmission> logger,
        VoiceSidechatModelSpec continuation, VoiceSidechatModelSpec? firstContact)
    {
        _connectionString = configuration.GetConnectionString("Postgres")
            ?? throw new InvalidOperationException("Required configuration 'ConnectionStrings:Postgres' is missing or empty.");
        _roster = roster;
        _clock = clock;
        _continuation = continuation;
        var section = configuration.GetSection("Channels:Sidechat");
        if (section["FirstContactEnabled"] is { } firstContactEnabled)
        {
            if (!bool.TryParse(firstContactEnabled, out var enabled))
                throw new InvalidOperationException("Channels:Sidechat:FirstContactEnabled must be true or false.");
            if (enabled)
                _firstContact = firstContact ?? throw new InvalidOperationException("This build has no local Sidechat first-contact model.");
        }
        _models = new VoiceSidechatModelRunner(_continuation.Load, _firstContact?.Load, logger);
    }

    internal Task WarmupCompletion => _models.WarmupCompletion;

    internal async Task<VoiceSidechatResult> DecideAsync(ChannelInboundReceipt receipt, Guid bindingId,
        ChannelReplySceneReader.Binding binding, string content, DateTime at, TimeSpan budget,
        CancellationToken cancellationToken)
    {
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        bounded.CancelAfter(budget);
        VoiceSidechatScene? scene = null;
        VoiceSidechatResult? early;
        var firstContact = false;
        try
        {
            await using (var ownerDb = await OwnerDb.ScopeAsync(_connectionString, receipt.OwnerUserId, bounded.Token,
                IsolationLevel.RepeatableRead))
            {
                if (receipt.ChannelMode == "text")
                {
                    var (source, crowd) = await _roster.ReadCrowdAsync(ownerDb.Connection, receipt.OwnerUserId, bindingId, binding,
                        receipt.NativeUserId, at, bounded.Token);
                    early = crowd.Crowded ? new(false, "reference_guard") : null;
                    if (early is null)
                    {
                        var reference = new ShadowScene("text", binding.AgentName, receipt.NativeUserId, content, at, [], null,
                            source, crowd, binding.AgentGender);
                        scene = await VoiceSidechatScene.ReadAsync(ownerDb.Connection, bindingId, receipt, binding, reference, bounded.Token);
                        if (scene is null) early = new(false, "source_unavailable");
                    }
                }
                else
                {
                    var reference = await ChannelReplySceneReader.ReadVoiceSceneAsync(ownerDb.Connection, _roster, bindingId,
                        binding, receipt, content, at, bounded.Token);
                    bounded.Token.ThrowIfCancellationRequested();
                    var decision = VoiceSidechatPolicy.ReferenceDecision(reference);
                    var maySeekFirstContact = decision == VoiceSidechatDecision.Score && receipt.VoiceOthersSpeaking == false
                        && _firstContact is not null && VoiceSidechatPolicy.IsFirstContactCandidate(reference, receipt.VoiceSpeechMilliseconds);
                    early = decision switch
                    {
                        VoiceSidechatDecision.Respond => new(true, "question_shortcut"),
                        VoiceSidechatDecision.Listen => new(false, "reference_guard"),
                        _ when receipt.VoiceOthersSpeaking != false => new(false, "overlap"),
                        // A confirmed Sidechat playback also meets the reference query's playback filter.
                        _ when reference.LastReply is null && !maySeekFirstContact => new(false, "outside_continuation"),
                        _ => null,
                    };
                    if (early is null)
                    {
                        scene = await VoiceSidechatScene.ReadAsync(ownerDb.Connection, bindingId, receipt, binding, reference, bounded.Token);
                        if (scene is null)
                            early = new(false, "source_unavailable");
                        else if (scene.Playback is null && maySeekFirstContact)
                            firstContact = true;
                        else if (!VoiceSidechatPolicy.InContinuation(reference, scene.History, scene.Playback))
                            early = new(false, "outside_continuation");
                        else if (reference.CrowdOrNone.PresentUserIds is { Count: > 0 } members)
                        {
                            var names = await ChannelKnownNames.ReadOtherPeopleAsync(ownerDb.Connection, receipt, binding.BotId,
                                members, at, bounded.Token);
                            scene = scene with { Request = scene.Request with { OtherPeople = names } };
                        }
                    }
                }
            }
            bounded.Token.ThrowIfCancellationRequested();
            if (early is not null)
                return early;
        }
        catch (OperationCanceledException) when (bounded.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            return new(false, "timeout");
        }
        catch (Exception exception) when (exception is NpgsqlException or TimeoutException)
        {
            return new(false, "scene_unavailable");
        }

        var model = firstContact ? _firstContact! : _continuation;
        var started = _clock.GetTimestamp();
        var inference = _models.TryStart(scene!.Request, firstContact, bounded.Token);
        if (inference is null)
            return new(false, "busy", ModelRevision: model.Revision);
        try
        {
            var score = await inference.WaitAsync(bounded.Token);
            bounded.Token.ThrowIfCancellationRequested();
            return score is { } probability
                ? new(probability >= model.Threshold, "scored", probability, _clock.GetElapsedTime(started).TotalMilliseconds, model.Revision)
                : new(false, "inference_unavailable", ModelRevision: model.Revision);
        }
        catch (OperationCanceledException) when (bounded.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            return new(false, "timeout", ModelRevision: model.Revision);
        }
    }

    public ValueTask DisposeAsync() => _models.DisposeAsync();
}
