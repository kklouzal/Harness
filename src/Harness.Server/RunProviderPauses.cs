using System.Collections.Concurrent;
using System.Text;
using Npgsql;

// Thrown out of RunWorker.ExecuteClaimedRunAsync once a paused run is durable: the worker lets it go without marking it
// terminal. Not an OperationCanceledException, so no cancellation or failure path takes it.
internal sealed class RunPausedException(ProviderOutageSnapshot outage)
    : Exception($"The run paused while {outage.ProviderName} is down.")
{
    internal ProviderOutageSnapshot Outage { get; } = outage;
}

/// <summary>
/// The run side of provider outages: it pauses runs on the shared tracker, resumes them when their provider answers
/// (spread a little, oldest first; RunProviderPlaces bounds how many run at once), ends them cleanly when their
/// provider is disabled, removed or changes model, and keeps the conversations' streams told so the web notice follows.
/// A run that ends while paused (cancel, Stop, voice stop word, disablement, deletion) has no worker to finish it: its
/// terminal bookkeeping (coding turn commit, subagent settlement, wakes) is handed to RunWorker's detached settlement.
/// </summary>
internal sealed class RunProviderPauses : IProviderOutageListener
{
    private static readonly TimeSpan ReconcileInterval = TimeSpan.FromSeconds(60);
    private readonly string _connectionString;
    private readonly RunWorkerWakeSignal _wake;
    private readonly AssistantDeltaBroadcaster _broadcaster;
    private readonly ILogger<RunProviderPauses> _logger;
    // Runs this process knows to be paused: the ones it paused and the ones a previous process left (RecoverAsync).
    private readonly ConcurrentDictionary<Guid, RunProviderPauseStore.PausedRun> _paused = new();
    // The runs among them whose pause is still being committed. Their rows show no pause yet, which the reconciler would
    // otherwise read as a pause that ended.
    private readonly ConcurrentDictionary<Guid, byte> _committing = new();
    private readonly ReconcileSignal _reconcile = new();
    private readonly List<IProviderOutageListener> _notices = [];

    public RunProviderPauses(IConfiguration configuration, ProviderOutageTracker tracker, RunWorkerWakeSignal wake,
        AssistantDeltaBroadcaster broadcaster, RunCancellationCoordinator cancellations, ILogger<RunProviderPauses> logger)
    {
        _connectionString = ConfigurationValue.Required(configuration.GetConnectionString("Postgres"), "ConnectionStrings:Postgres");
        Tracker = tracker;
        _wake = wake;
        _broadcaster = broadcaster;
        _logger = logger;
        tracker.AddListener(this);
        // Every cancellation path signals the coordinator; one for a run no worker holds may have ended a pause.
        cancellations.UnregisteredCancellation = runId =>
        {
            if (_paused.ContainsKey(runId)) _reconcile.Signal();
        };
    }

    internal ProviderOutageTracker Tracker { get; }

    // RunWorker's terminal bookkeeping for a run that ended while paused.
    internal Func<RunProviderPauseStore.PausedRun, CancellationToken, Task>? DetachedSettlement { get; set; }

    internal int PausedCount => _paused.Count;

    internal async Task<ProviderOutageSnapshot> PauseAsync(string connectionString, RunWorker.RunClaim claim, ProviderConfig provider,
        ProviderTransientRetry.Failure failure, RunResumeState state, CancellationToken cancellationToken)
    {
        // Report first: the outage (and its prober) exists before the run depends on it, and a joined outage keeps its
        // schedule. A crash in between leaves an outage row without runs: the next start restores and probes it, and its
        // recovery resumes nothing.
        return await JoinAsync(connectionString, claim, await Tracker.ReportAsync(provider, claim.OwnerUserId, failure, cancellationToken),
            state, cancellationToken);
    }

    /// <summary>Pauses a run for an outage that is already known, without another report of it.</summary>
    internal async Task<ProviderOutageSnapshot> JoinAsync(string connectionString, RunWorker.RunClaim claim, ProviderOutageSnapshot outage,
        RunResumeState state, CancellationToken cancellationToken)
    {
        // Known before the commit, so a pause that ends at once (claimed after a quick recovery) is never settled twice.
        _committing[claim.Id] = 0;
        _paused[claim.Id] = new(claim.Id, claim.OwnerUserId, claim.ConversationId, claim.ProviderId, claim.ProviderName,
            claim.ProviderType, claim.ProviderModel, outage.Since, claim.ParentConversationId, claim.TeamConversationId, null);
        var paused = false;
        try { paused = await RunProviderPauseStore.PauseAsync(connectionString, claim, outage.Since, state, cancellationToken); }
        finally
        {
            // Not paused: the caller's worker still owns the run's end.
            if (!paused) _paused.TryRemove(claim.Id, out _);
            _committing.TryRemove(claim.Id, out _);
        }
        if (!paused)
            throw new OperationCanceledException(
                "Run was cancelled or its execution authority expired before it could pause.", cancellationToken);
        // The outage may have ended while this pause committed, after its recovery passed this owner: the run resumes
        // itself rather than wait for an outage that no longer exists.
        if (!Tracker.IsDown(claim.ProviderId))
        {
            await RunProviderPauseStore.ResumeNowAsync(connectionString, claim.OwnerUserId, [claim.Id], CancellationToken.None);
            _wake.Signal();
        }
        Notify(claim.OwnerUserId, claim.ConversationId, claim.ParentConversationId);
        return outage;
    }

    // A worker claimed the run again: it is no longer paused, and its execution owns its end.
    internal void Claimed(Guid runId) => _paused.TryRemove(runId, out _);

    // Cloak channel notices follow the same transitions (ChannelOutageNotices).
    internal void AddNoticeListener(IProviderOutageListener listener)
    {
        lock (_notices) _notices.Add(listener);
    }

    /// <summary>Startup, before workers claim: restore recorded outages, resume orphans, learn the paused runs.</summary>
    internal async Task RecoverAsync(CancellationToken cancellationToken)
    {
        foreach (var (outage, owner) in await RunProviderPauseStore.RecoverAsync(_connectionString, cancellationToken))
            Tracker.Restore(outage, owner);
        foreach (var owner in await RunProviderPauseStore.OwnersAsync(_connectionString, cancellationToken))
            foreach (var run in await RunProviderPauseStore.ListAsync(_connectionString, owner, null, cancellationToken,
                includeResuming: true))
                _paused[run.Id] = run;
        _wake.Signal();
    }

    public async Task OutageChangedAsync(ProviderOutageSnapshot outage, CancellationToken cancellationToken)
    {
        foreach (var run in _paused.Values.Where(run => run.ProviderId == outage.ProviderId))
            Notify(run.OwnerUserId, run.ConversationId, run.ParentConversationId);
        // Each probe is also a bounded moment to notice pauses that ended without a worker.
        _reconcile.Signal();
        foreach (var notice in Notices()) await notice.OutageChangedAsync(outage, cancellationToken);
    }

    public async Task ProviderRecoveredAsync(Guid providerId, ProviderConfig live, CancellationToken cancellationToken)
    {
        var rank = 0;
        foreach (var owner in await RunProviderPauseStore.OwnersAsync(_connectionString, cancellationToken))
        {
            var resumed = await RunProviderPauseStore.ResumeAsync(_connectionString, owner, live, rank, cancellationToken);
            rank += resumed.Count;
            foreach (var run in resumed) Notify(run.OwnerUserId, run.ConversationId, run.ParentConversationId);
        }
        if (rank > 0 && _logger.IsEnabled(LogLevel.Information))
            _logger.LogInformation("Resuming {Count} run(s) paused for provider {ProviderId}", rank, providerId);
        _wake.Signal();
        foreach (var notice in Notices()) await notice.ProviderRecoveredAsync(providerId, live, cancellationToken);
    }

    public async Task ProviderGoneAsync(Guid providerId, string reason, CancellationToken cancellationToken)
    {
        foreach (var owner in await RunProviderPauseStore.OwnersAsync(_connectionString, cancellationToken))
            foreach (var conversation in await RunProviderPauseStore.FailAsync(_connectionString, owner, providerId, reason, cancellationToken))
                _broadcaster.NotifyDurableStateChanged(owner, conversation);
        _wake.Signal();
        foreach (var notice in Notices()) await notice.ProviderGoneAsync(providerId, reason, cancellationToken);
    }

    /// <summary>Settles pauses that ended without a worker until the host stops. Owned by RunWorker.</summary>
    internal async Task RunReconcilerAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            await _reconcile.WaitAsync(ReconcileInterval, stoppingToken);
            if (_paused.IsEmpty) continue;
            try { await ReconcileAsync(stoppingToken); }
            catch (Exception exception) when (exception is NpgsqlException or TimeoutException)
            {
                if (_logger.IsEnabled(LogLevel.Warning))
                    _logger.LogWarning(exception, "Paused runs could not be reconciled; retrying");
            }
        }
    }

    internal async Task ReconcileAsync(CancellationToken cancellationToken)
    {
        foreach (var group in _paused.Values.Where(run => !_committing.ContainsKey(run.Id)).GroupBy(run => run.OwnerUserId).ToArray())
        {
            var ids = group.Select(run => run.Id).ToArray();
            var states = new Dictionary<Guid, (string Status, bool Paused)>();
            await using (var ownerDb = await OwnerDb.ScopeAsync(_connectionString, group.Key, cancellationToken))
            await using (var command = new NpgsqlCommand(
                "SELECT id, status, provider_wait_since IS NOT NULL FROM runs WHERE owner_user_id=@owner AND id = ANY(@ids)",
                ownerDb.Connection))
            {
                command.Parameters.AddWithValue("owner", group.Key);
                command.Parameters.AddWithValue("ids", ids);
                await using var reader = await command.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                    states[reader.GetGuid(0)] = (reader.GetString(1), reader.GetBoolean(2));
            }
            // A paused run whose execution authority ended without leaving 'running' (a scheduled run's cancellation or
            // timeout, an expired subagent parent) is claimed now: its worker finds the authority gone and ends it as usual.
            if (await RunProviderPauseStore.ResumeWithoutAuthorityAsync(_connectionString, group.Key, ids, cancellationToken) > 0)
                _wake.Signal();
            foreach (var run in group)
            {
                if (!states.TryGetValue(run.Id, out var state))
                {
                    // Deleted with its conversation: nothing is left to settle.
                    if (_paused.TryRemove(run.Id, out _)) PauseEnded();
                    continue;
                }
                // Settling the runs before it takes time, in which a run can be claimed and pause again: that pause is a new one.
                if (state.Paused || !_paused.TryGetValue(run.Id, out var current) || !ReferenceEquals(current, run)
                    || !_paused.TryRemove(run.Id, out _)) continue;
                PauseEnded();
                // Still running without a pause means a worker claimed it; it owns its end.
                if (state.Status == "running") continue;
                if (DetachedSettlement is not { } settle) continue;
                try { await settle(run, cancellationToken); }
                catch
                {
                    _paused.TryAdd(run.Id, run); // Kept, so the next pass settles it again.
                    throw;
                }
            }
        }
    }

    private IProviderOutageListener[] Notices()
    {
        lock (_notices) return [.. _notices];
    }

    // A pause ended without a provider transition (cancel, Stop, deletion): notices follow at once, not at their next pass.
    private void PauseEnded()
    {
        foreach (var notice in Notices().OfType<IProviderPauseEndListener>()) notice.PauseEnded();
    }

    private void Notify(Guid owner, Guid conversation, Guid? parent)
    {
        _broadcaster.NotifyDurableStateChanged(owner, conversation);
        if (parent is { } parentConversation) _broadcaster.NotifyDurableStateChanged(owner, parentConversation);
    }

    private sealed class ReconcileSignal : CoalescingWakeSignal;
}

/// <summary>
/// The live stream of a resumed run's first call. The interrupted partial is shown again at once. A continuation's
/// deltas follow it directly. A regenerated turn (no continuation, a tool call had started, or the provider refused)
/// publishes nothing while it repeats what is already on screen and only what goes beyond it, so a deterministic
/// provider (TensorFold) looks seamless; if the regenerated text differs, the stream is reset and shows it instead.
/// </summary>
internal sealed class ResumedTurnStream(RunResumePartial partial, bool continuing, AssistantDeltaBroadcaster? broadcaster,
    RunWorker.RunClaim claim)
{
    private readonly string _shownContent = partial.Content ?? "";
    private readonly string _shownReasoning = partial.Reasoning ?? "";
    private readonly StringBuilder _content = new();
    private readonly StringBuilder _reasoning = new();
    private bool _diverged;

    internal int ContinuedContentBytes => continuing ? Encoding.UTF8.GetByteCount(_shownContent) : 0;
    internal int ContinuedReasoningBytes => continuing ? Encoding.UTF8.GetByteCount(_shownReasoning) : 0;

    internal void ShowPartial()
    {
        Publish(_shownReasoning, reasoning: true);
        Publish(_shownContent, reasoning: false);
        _content.Clear();
        _reasoning.Clear();
        _diverged = false;
    }

    internal void Content(string delta)
    {
        if (continuing) Publish(delta, reasoning: false);
        else Reconcile(delta, reasoning: false);
    }

    internal void Reasoning(string delta)
    {
        if (continuing) Publish(delta, reasoning: true);
        else Reconcile(delta, reasoning: true);
    }

    // Consistent while the regenerated reasoning and reply could still be what is shown: reasoning a prefix of the shown
    // reasoning (or extending it while no reply was shown); once a reply starts, the same reasoning and a reply compatible
    // with the shown one. Every earlier delta matched what is shown as far as both reach, so only this one is compared.
    private void Reconcile(string delta, bool reasoning)
    {
        if (_diverged)
        {
            Publish(delta, reasoning);
            return;
        }
        var (regenerated, shown) = reasoning ? (_reasoning, _shownReasoning) : (_content, _shownContent);
        var overlap = Math.Clamp(shown.Length - regenerated.Length, 0, delta.Length);
        var matches = overlap == 0 || delta.AsSpan(0, overlap).SequenceEqual(shown.AsSpan(regenerated.Length, overlap));
        regenerated.Append(delta);
        if (matches && (_content.Length == 0
                ? _reasoning.Length <= _shownReasoning.Length || _shownContent.Length == 0
                : _reasoning.Length == _shownReasoning.Length))
        {
            Publish(delta[overlap..], reasoning);
            return;
        }
        _diverged = true;
        broadcaster?.ResetProviderTurn(claim.OwnerUserId, claim.ConversationId, claim.Id);
        Publish(_reasoning.ToString(), reasoning: true);
        Publish(_content.ToString(), reasoning: false);
    }

    private void Publish(string text, bool reasoning)
    {
        if (text.Length == 0) return;
        if (reasoning) broadcaster?.PublishReasoning(claim.OwnerUserId, claim.ConversationId, claim.Id, text);
        else broadcaster?.Publish(claim.OwnerUserId, claim.ConversationId, claim.Id, text);
    }

    /// <summary>The partial to keep when this call is interrupted again.</summary>
    internal RunResumePartial? PartialForPause(HarnessPartialTurn received, bool toolCallStarted)
    {
        if (continuing)
            return new()
            {
                Content = _shownContent + (received.Content ?? ""),
                Reasoning = Join(_shownReasoning, received.ReasoningContent),
                ToolCallStarted = toolCallStarted
            };
        var regenerated = Encoding.UTF8.GetByteCount(received.Content ?? "") + Encoding.UTF8.GetByteCount(received.ReasoningContent ?? "");
        var shown = Encoding.UTF8.GetByteCount(_shownContent) + Encoding.UTF8.GetByteCount(_shownReasoning);
        // Still consistent with what is shown and no longer: keep showing the earlier partial.
        if (!_diverged && regenerated <= shown)
            return partial with { ToolCallStarted = partial.ToolCallStarted || toolCallStarted };
        return string.IsNullOrEmpty(received.Content) && string.IsNullOrEmpty(received.ReasoningContent) ? null
            : new()
            {
                Content = string.IsNullOrEmpty(received.Content) ? null : received.Content,
                Reasoning = string.IsNullOrEmpty(received.ReasoningContent) ? null : received.ReasoningContent,
                ToolCallStarted = toolCallStarted
            };
    }

    /// <summary>The partial output a failure (not an outage) saves.</summary>
    internal HarnessPartialTurn Saved(HarnessPartialTurn received) =>
        PartialForPause(received, false) is { } kept ? new(kept.Content, kept.Reasoning) : received;

    /// <summary>A continuation's turn: the interrupted reply plus what the provider added.</summary>
    internal HarnessTurnResult Continued(HarnessTurnResult turn) => turn with
    {
        AssistantContent = _shownContent + (turn.AssistantContent ?? ""),
        ReasoningContent = Join(_shownReasoning, turn.ReasoningContent)
    };

    private static string? Join(string shown, string? added) =>
        string.IsNullOrEmpty(added) ? (shown.Length == 0 ? null : shown) : shown + added;
}
