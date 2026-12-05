using System.Data;
using System.Text.Json;
using Npgsql;


internal sealed record VoiceSidechatResult(bool Admits, string Decision, double? Score = null, double? InferenceMs = null,
    string ModelRevision = VoiceSidechatClient.ModelRevision);

/// <summary>
/// Scoring for opt-in voice bindings at the reference policy's operating point. The database scope ends before the
/// network call. The configured scorer also retains its own native slots until inference actually completes.
/// </summary>
internal sealed class VoiceSidechatAdmission : IDisposable
{
    internal const string LiveReason = "sidechat";
    internal const double AudienceReferenceThreshold = 0.99;

    private readonly HashSet<Guid> _bindings = [];
    private readonly VoiceSidechatClient? _client;
    private readonly bool _firstContactEnabled;
    private readonly string _connectionString;
    private readonly AudienceRoster _roster;
    private readonly TimeProvider _clock;
    private readonly SemaphoreSlim _inferences = new(ChannelAudienceAdmission.MaxInferences, ChannelAudienceAdmission.MaxInferences);

    public VoiceSidechatAdmission(IConfiguration configuration, AudienceRoster roster, TimeProvider clock)
    {
        _connectionString = configuration.GetConnectionString("Postgres")
            ?? throw new InvalidOperationException("Required configuration 'ConnectionStrings:Postgres' is missing or empty.");
        _roster = roster;
        _clock = clock;
        var section = configuration.GetSection("Channels:Sidechat");
        foreach (var binding in section.GetSection("BindingIds").GetChildren())
        {
            if (!Guid.TryParse(binding.Value, out var id) || id == Guid.Empty || !_bindings.Add(id))
                throw new InvalidOperationException("Channels:Sidechat:BindingIds must contain distinct non-empty binding IDs.");
        }

        if (_bindings.Count == 0)
            return;
        if (!Uri.TryCreate(section["Endpoint"], UriKind.Absolute, out var endpoint) || section["ApiKey"] is not { } apiKey)
            throw new InvalidOperationException("Channels:Sidechat requires an endpoint and API key when a binding is selected.");
        if (section["FirstContactEnabled"] is { } firstContactEnabled
            && !bool.TryParse(firstContactEnabled, out _firstContactEnabled))
            throw new InvalidOperationException("Channels:Sidechat:FirstContactEnabled must be true or false.");
        _client = new VoiceSidechatClient(endpoint, apiKey, section["TrustedRootFile"]);
    }

    /// <summary>Recheck against the locked binding before using a decision from outside the admission transaction.</summary>
    internal bool Selects(Guid bindingId, ChannelInboundReceipt receipt, double? audienceThreshold) =>
        Supports(receipt) && audienceThreshold == AudienceReferenceThreshold && _bindings.Contains(bindingId);

    internal static bool Supports(ChannelInboundReceipt receipt) =>
        receipt.ChannelMode == "voice" && receipt.ConversationKind == "group" && receipt.TurnRevision == 0
        && receipt.VoiceOthersSpeaking.HasValue;

    internal async Task<VoiceSidechatResult> DecideAsync(ChannelInboundReceipt receipt, Guid bindingId,
        ChannelAddresseeShadowWorker.Binding binding, string content, DateTime at, TimeSpan budget,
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
                var reference = await ChannelAddresseeShadowWorker.ReadSceneAsync(ownerDb.Connection, _roster, receipt.OwnerUserId,
                    bindingId, binding, receipt.Id, receipt.NativeUserId, content, at, bounded.Token);
                bounded.Token.ThrowIfCancellationRequested();
                var decision = VoiceSidechatPolicy.ReferenceDecision(reference);
                var maySeekFirstContact = decision == VoiceSidechatDecision.Score && receipt.VoiceOthersSpeaking == false
                    && _firstContactEnabled && VoiceSidechatPolicy.IsFirstContactCandidate(reference);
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
                    scene = await VoiceSidechatScene.ReadAsync(ownerDb.Connection, receipt.OwnerUserId, bindingId, receipt.Id,
                        reference, bounded.Token);
                    if (scene is null)
                        early = new(false, "source_unavailable");
                    else if (scene.Playback is null && maySeekFirstContact)
                        firstContact = true;
                    else if (!VoiceSidechatPolicy.InContinuation(reference, scene.History, scene.Playback))
                        early = new(false, "outside_continuation");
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

        var revision = firstContact ? VoiceSidechatClient.FirstContactModelRevision : VoiceSidechatClient.ModelRevision;
        if (!_inferences.Wait(0))
            return new(false, "busy", ModelRevision: revision);
        try
        {
            var started = _clock.GetTimestamp();
            var score = await _client!.ScoreAsync(scene!.Request, firstContact, bounded.Token);
            var threshold = firstContact ? VoiceSidechatPolicy.FirstContactThreshold : VoiceSidechatPolicy.Threshold;
            return new(score >= threshold, "scored", score, _clock.GetElapsedTime(started).TotalMilliseconds, revision);
        }
        catch (OperationCanceledException) when (bounded.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            return new(false, "timeout", ModelRevision: revision);
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or JsonException)
        {
            return new(false, "inference_unavailable", ModelRevision: revision);
        }
        finally
        {
            _inferences.Release();
        }
    }

    public void Dispose()
    {
        _client?.Dispose();
        _inferences.Dispose();
    }
}
