using System.Text.Json;
using System.Text.Json.Serialization;
using Npgsql;
using NpgsqlTypes;

// Pause on provider outage (docs/providers.md#provider-outages). Work that calls a
// shared HTTP model provider which stops answering pauses instead of failing:
// ProviderTransientRetry's quick retries come first for failures before output;
// once they are spent, or a stream disconnects after output, the work waits for
// the provider. One tracker per provider (not per run) probes it on the
// 30/60/90/90… schedule and, when it answers, wakes everything that waits.
internal static class ProviderOutageSchedule
{
    // Retry after 30 s, 60 s, 90 s, then every 90 s, indefinitely.
    internal static readonly TimeSpan[] Initial = [TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(90)];
    internal static readonly TimeSpan Steady = TimeSpan.FromSeconds(90);
    // A provider's Retry-After is honoured up to this bound, so a hostile or broken hint cannot park work for days.
    internal static readonly TimeSpan MaximumRetryAfter = TimeSpan.FromHours(1);
    // A real request that fails again this soon after a recovery continues that outage's schedule instead of
    // starting it over at 30 s.
    internal static readonly TimeSpan RecoveryGrace = TimeSpan.FromMinutes(2);
    // Resumes of runs waiting for one provider are spread this far apart, at most MaximumResumeSpread in total.
    internal static readonly TimeSpan ResumeStep = TimeSpan.FromMilliseconds(250);
    internal static readonly TimeSpan MaximumResumeSpread = TimeSpan.FromSeconds(5);

    // failedAttempts: scheduled attempts that failed since the outage opened (0 before the first).
    internal static TimeSpan Delay(int failedAttempts, TimeSpan? retryAfter = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(failedAttempts);
        var delay = failedAttempts < Initial.Length ? Initial[failedAttempts] : Steady;
        if (retryAfter is { } hint)
        {
            if (hint > MaximumRetryAfter) hint = MaximumRetryAfter;
            if (hint > delay) delay = hint;
        }
        return delay;
    }

    internal static TimeSpan ResumeOffset(int rank) =>
        TimeSpan.FromTicks(Math.Min(ResumeStep.Ticks * Math.Max(rank, 0), MaximumResumeSpread.Ticks));

    // Shared HTTP providers only: native Codex and Claude Code run their own loops in the owner's Pod and do not pause.
    internal static bool Participates(string providerType) => !ProviderScope.IsNative(providerType);
}

// What the web transcript and Cloak notices show; volatile operator state, never model context.
internal sealed record ProviderOutageSnapshot(
    Guid ProviderId, string ProviderName, DateTime Since, DateTime NextAttemptAt, int FailedAttempts, string Failure);

internal enum ProviderProbeOutcome { Up, Down, Gone }

internal sealed record ProviderProbeResult(ProviderProbeOutcome Outcome, ProviderConfig? Live = null, string? Detail = null)
{
    internal static ProviderProbeResult Up(ProviderConfig live) => new(ProviderProbeOutcome.Up, live);
    internal static ProviderProbeResult Down(string failure) => new(ProviderProbeOutcome.Down, null, failure);
    internal static ProviderProbeResult Gone(string reason) => new(ProviderProbeOutcome.Gone, null, reason);
}

internal interface IProviderOutageProbe
{
    // One cheap check that sends no generation: the live registry row, then the adapter's health route.
    Task<ProviderProbeResult> ProbeAsync(Guid providerId, Guid ownerUserId, CancellationToken cancellationToken);
}

internal sealed class ProviderOutageProbe(IProviderRegistryReader registry, ProviderAdapterCatalog adapters) : IProviderOutageProbe
{
    internal static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    public async Task<ProviderProbeResult> ProbeAsync(Guid providerId, Guid ownerUserId, CancellationToken cancellationToken)
    {
        var live = await registry.GetAsync(ownerUserId, providerId, cancellationToken);
        if (live is null || !live.Enabled)
            return ProviderProbeResult.Gone("The provider was disabled or removed while this run waited for it.");
        if (!adapters.TryResolveCapability<IProviderHealthCapability>(live.Type, out var health))
            return ProviderProbeResult.Gone("The provider no longer offers a health check.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(Timeout);
        try
        {
            var status = await health!.GetHealthAsync(live, deadline.Token);
            return status.State == ProviderHealthState.Reachable
                ? ProviderProbeResult.Up(live)
                : ProviderProbeResult.Down("health check unavailable");
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested
            && exception is HttpRequestException or IOException or TimeoutException or OperationCanceledException
                or ProviderUnavailableException or ProviderProtocolException)
        {
            return ProviderProbeResult.Down("health check unavailable");
        }
    }
}

// Durable mirror of the tracker (provider_outages), so the schedule and the notice survive a restart.
internal interface IProviderOutageStore
{
    Task SaveAsync(ProviderOutageSnapshot outage, CancellationToken cancellationToken);
    Task DeleteAsync(Guid providerId, CancellationToken cancellationToken);
}

// Told about every transition, after the tracker's own state and store changed.
internal interface IProviderOutageListener
{
    Task OutageChangedAsync(ProviderOutageSnapshot outage, CancellationToken cancellationToken);
    // live: the registry row the successful probe used (a paused run resumes on it when only connection settings changed).
    Task ProviderRecoveredAsync(Guid providerId, ProviderConfig live, CancellationToken cancellationToken);
    Task ProviderGoneAsync(Guid providerId, string reason, CancellationToken cancellationToken);
}

/// <summary>
/// One outage per provider ID. The first unit that reports a failure opens it and starts its single prober; every
/// later report joins it (a Retry-After can only push the next attempt later). Probing runs the 30/60/90/90… schedule
/// until the provider answers (recovered: listeners resume everything waiting), is disabled, removed or loses its
/// health check (gone: listeners end the waiting work cleanly), or the host stops. Only shared HTTP providers
/// participate (native Codex and Claude Code are the only private provider types, and they never pause).
/// </summary>
internal sealed class ProviderOutageTracker : IAsyncDisposable
{
    private readonly IProviderOutageProbe _probe;
    private readonly IProviderOutageStore _store;
    private readonly TimeProvider _clock;
    private readonly ILogger<ProviderOutageTracker> _logger;
    private readonly object _gate = new();
    private readonly Dictionary<Guid, Outage> _outages = [];
    private readonly Dictionary<Guid, Recovered> _recent = [];
    private readonly List<IProviderOutageListener> _listeners = [];
    private readonly CancellationTokenSource _lifetime = new();
    private bool _disposed;

    public ProviderOutageTracker(IProviderOutageProbe probe, IProviderOutageStore store, ILogger<ProviderOutageTracker> logger,
        TimeProvider? clock = null)
    {
        _probe = probe;
        _store = store;
        _logger = logger;
        _clock = clock ?? TimeProvider.System;
    }

    internal void AddListener(IProviderOutageListener listener)
    {
        lock (_gate) _listeners.Add(listener);
    }

    internal ProviderOutageSnapshot? Get(Guid providerId)
    {
        lock (_gate) return _outages.TryGetValue(providerId, out var outage) ? outage.Snapshot : null;
    }

    internal bool IsDown(Guid providerId) => Get(providerId) is not null;

    internal IReadOnlyList<ProviderOutageSnapshot> Current()
    {
        lock (_gate) return [.. _outages.Values.Select(outage => outage.Snapshot)];
    }

    /// <summary>
    /// A unit's provider is down: open or join its outage. ownerUserId is an account allowed to read the shared
    /// provider row (the reporter), which the probe reads it as.
    /// </summary>
    internal async Task<ProviderOutageSnapshot> ReportAsync(ProviderConfig provider, Guid ownerUserId,
        ProviderTransientRetry.Failure failure, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(provider);
        if (!ProviderOutageSchedule.Participates(provider.Type))
            throw new ArgumentException("Native providers do not pause on outage.", nameof(provider));
        var now = _clock.GetUtcNow().UtcDateTime;
        var description = ProviderTransientRetry.Describe(failure);
        Outage outage;
        bool opened;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            opened = !_outages.TryGetValue(provider.Id, out outage!);
            if (opened)
            {
                // A failure soon after a recovery continues that outage: same start, schedule where it was.
                var continued = _recent.Remove(provider.Id, out var recovered)
                    && now - recovered.At <= ProviderOutageSchedule.RecoveryGrace;
                var since = continued ? recovered!.Since : now;
                var failed = continued ? recovered!.FailedAttempts : 0;
                outage = new Outage(provider.Id, ownerUserId, new(provider.Id, provider.Name, since,
                    now + ProviderOutageSchedule.Delay(failed, failure.RetryAfter), failed, description));
                _outages.Add(provider.Id, outage);
            }
            else if (failure.RetryAfter is { } hint)
            {
                // Joining never resets the schedule; a provider's own hint can only make the next attempt later.
                var asked = now + (hint > ProviderOutageSchedule.MaximumRetryAfter ? ProviderOutageSchedule.MaximumRetryAfter : hint);
                if (asked > outage.Snapshot.NextAttemptAt)
                {
                    outage.Snapshot = outage.Snapshot with { NextAttemptAt = asked, Failure = description };
                    outage.Kick();
                }
            }
        }
        if (opened)
        {
            if (_logger.IsEnabled(LogLevel.Warning))
                _logger.LogWarning("Provider {ProviderId} ({ProviderName}) is down ({Failure}); work on it pauses and Harness retries at {NextAttempt:O}",
                    provider.Id, provider.Name, description, outage.Snapshot.NextAttemptAt);
            // The prober first: an outage in memory is always probed. The durable mirror and the notices are presentation and
            // restart state, so neither the reporter's cancellation nor a storage failure can leave an outage unprobed.
            outage.Prober = Task.Run(() => ProbeLoopAsync(outage), CancellationToken.None);
            await SaveQuietlyAsync(outage.Snapshot, CancellationToken.None);
            await NotifyChangedAsync(outage.Snapshot, CancellationToken.None);
        }
        return outage.Snapshot;
    }

    /// <summary>Restores an outage a previous process recorded, with its schedule (startup reconciliation).</summary>
    internal void Restore(ProviderOutageSnapshot snapshot, Guid ownerUserId)
    {
        Outage outage;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_outages.ContainsKey(snapshot.ProviderId)) return;
            outage = new Outage(snapshot.ProviderId, ownerUserId, snapshot);
            _outages.Add(snapshot.ProviderId, outage);
        }
        outage.Prober = Task.Run(() => ProbeLoopAsync(outage), CancellationToken.None);
    }

    /// <summary>The provider's registry row changed (edited, disabled, removed): probe now rather than at the next attempt.</summary>
    internal void ProviderChanged(Guid providerId)
    {
        lock (_gate)
            if (_outages.TryGetValue(providerId, out var outage)) outage.Kick(immediately: true);
    }

    private async Task ProbeLoopAsync(Outage outage)
    {
        var token = _lifetime.Token;
        try
        {
            while (true)
            {
                Task kicked;
                TimeSpan wait;
                lock (_gate)
                {
                    kicked = outage.Kicked;
                    wait = outage.Immediate ? TimeSpan.Zero : outage.Snapshot.NextAttemptAt - _clock.GetUtcNow().UtcDateTime;
                    outage.Immediate = false;
                }
                if (wait > TimeSpan.Zero)
                {
                    using var delay = CancellationTokenSource.CreateLinkedTokenSource(token);
                    var timer = Task.Delay(wait, _clock, delay.Token);
                    var woke = await Task.WhenAny(timer, kicked);
                    await delay.CancelAsync();
                    if (ReferenceEquals(woke, kicked)) continue;
                    token.ThrowIfCancellationRequested();
                    // A Retry-After that pushed the attempt later can race the timer: wait on rather than probe early.
                    lock (_gate)
                        if (!outage.Immediate && outage.Snapshot.NextAttemptAt > _clock.GetUtcNow().UtcDateTime) continue;
                }
                ProviderProbeResult result;
                try { result = await _probe.ProbeAsync(outage.ProviderId, outage.OwnerUserId, token); }
                catch (Exception exception) when (!token.IsCancellationRequested && exception is not OutOfMemoryException)
                {
                    // The registry could not be read: no evidence either way, so keep the schedule.
                    if (_logger.IsEnabled(LogLevel.Warning))
                        _logger.LogWarning(exception, "Provider outage probe for {ProviderId} could not run", outage.ProviderId);
                    result = ProviderProbeResult.Down("probe unavailable");
                }
                if (result.Outcome == ProviderProbeOutcome.Down)
                {
                    ProviderOutageSnapshot next;
                    lock (_gate)
                    {
                        var failed = outage.Snapshot.FailedAttempts + 1;
                        next = outage.Snapshot = outage.Snapshot with
                        {
                            FailedAttempts = failed,
                            NextAttemptAt = _clock.GetUtcNow().UtcDateTime + ProviderOutageSchedule.Delay(failed)
                        };
                    }
                    if (_logger.IsEnabled(LogLevel.Information))
                        _logger.LogInformation("Provider {ProviderId} is still down after attempt {Attempt}; next attempt at {NextAttempt:O}",
                            outage.ProviderId, next.FailedAttempts, next.NextAttemptAt);
                    await SaveQuietlyAsync(next, token);
                    await NotifyChangedAsync(next, token);
                    continue;
                }
                await EndAsync(outage, result, token);
                return;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // Unexpected (probe, store and listener failures are handled above): the durable row stays and the next process
            // restores the outage; this one is forgotten so new failures open a fresh outage with a prober.
            if (_logger.IsEnabled(LogLevel.Error))
                _logger.LogError(exception, "Provider outage tracking for {ProviderId} stopped", outage.ProviderId);
            lock (_gate) if (_outages.TryGetValue(outage.ProviderId, out var current) && ReferenceEquals(current, outage))
                _outages.Remove(outage.ProviderId);
        }
    }

    private async Task EndAsync(Outage outage, ProviderProbeResult result, CancellationToken token)
    {
        IProviderOutageListener[] listeners;
        var downFor = _clock.GetUtcNow().UtcDateTime - outage.Snapshot.Since;
        // Forget the outage first: a unit that finds the provider down from now on opens a new one (with its own prober),
        // and a run that joined this one and commits its pause after the listeners passed its owner resumes itself
        // (RunProviderPauses.PauseAsync checks IsDown after its commit). The durable row stays until the listeners
        // succeed, so a crash in between makes the next process probe again and repeat the (idempotent) resume.
        lock (_gate)
        {
            listeners = [.. _listeners];
            if (_outages.TryGetValue(outage.ProviderId, out var current) && ReferenceEquals(current, outage))
                _outages.Remove(outage.ProviderId);
            if (result.Outcome == ProviderProbeOutcome.Up)
            {
                var now = _clock.GetUtcNow().UtcDateTime;
                _recent[outage.ProviderId] = new(now, outage.Snapshot.Since, outage.Snapshot.FailedAttempts);
                // Bounded: only providers that recovered within the grace window matter.
                foreach (var stale in _recent.Where(item => now - item.Value.At > ProviderOutageSchedule.RecoveryGrace)
                    .Select(item => item.Key).ToArray()) _recent.Remove(stale);
            }
        }
        if (_logger.IsEnabled(LogLevel.Warning))
        {
            if (result.Outcome == ProviderProbeOutcome.Up)
                _logger.LogWarning("Provider {ProviderId} answers again after {DownSeconds:F0} s; resuming paused work",
                    outage.ProviderId, downFor.TotalSeconds);
            else
                _logger.LogWarning("Provider {ProviderId} stopped being usable while down: {Reason}", outage.ProviderId, result.Detail);
        }
        // Each listener's work is idempotent; one that fails (storage, say) is retried until it succeeds, so no paused run
        // is stranded until a restart.
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                foreach (var listener in listeners)
                {
                    if (result.Outcome == ProviderProbeOutcome.Up)
                        await listener.ProviderRecoveredAsync(outage.ProviderId, result.Live!, token);
                    else await listener.ProviderGoneAsync(outage.ProviderId, result.Detail!, token);
                }
                await _store.DeleteAsync(outage.ProviderId, token);
                return;
            }
            catch (Exception exception) when (!token.IsCancellationRequested && exception is not OutOfMemoryException)
            {
                if (_logger.IsEnabled(LogLevel.Error))
                    _logger.LogError(exception, "Ending the outage of provider {ProviderId} failed; retrying", outage.ProviderId);
                await Task.Delay(ProviderOutageSchedule.Delay(Math.Min(attempt, ProviderOutageSchedule.Initial.Length)), _clock, token);
            }
        }
    }

    private async Task SaveQuietlyAsync(ProviderOutageSnapshot snapshot, CancellationToken token)
    {
        // The durable mirror serves the notice and a restart; the live schedule does not depend on it.
        try { await _store.SaveAsync(snapshot, token); }
        catch (Exception exception) when (exception is NpgsqlException or TimeoutException)
        {
            if (_logger.IsEnabled(LogLevel.Warning))
                _logger.LogWarning(exception, "Could not record the outage schedule of provider {ProviderId}", snapshot.ProviderId);
        }
    }

    private async Task NotifyChangedAsync(ProviderOutageSnapshot snapshot, CancellationToken token)
    {
        IProviderOutageListener[] listeners;
        lock (_gate) listeners = [.. _listeners];
        foreach (var listener in listeners)
        {
            try { await listener.OutageChangedAsync(snapshot, token); }
            catch (Exception exception) when (exception is not OperationCanceledException and not OutOfMemoryException)
            {
                // Notices are presentation; the outage itself is unaffected.
                if (_logger.IsEnabled(LogLevel.Warning))
                    _logger.LogWarning(exception, "An outage notice for provider {ProviderId} could not be updated", snapshot.ProviderId);
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        Task?[] probers;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            probers = [.. _outages.Values.Select(outage => outage.Prober)];
        }
        await _lifetime.CancelAsync();
        foreach (var prober in probers.OfType<Task>())
        {
            try { await prober; }
            catch (OperationCanceledException) { }
        }
        _lifetime.Dispose();
    }

    private sealed class Outage(Guid providerId, Guid ownerUserId, ProviderOutageSnapshot snapshot)
    {
        private TaskCompletionSource _kicked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Guid ProviderId { get; } = providerId;
        internal Guid OwnerUserId { get; } = ownerUserId;
        internal ProviderOutageSnapshot Snapshot { get; set; } = snapshot;
        internal Task? Prober { get; set; }
        internal bool Immediate { get; set; }
        internal Task Kicked => _kicked.Task;

        // Under the tracker's gate.
        internal void Kick(bool immediately = false)
        {
            if (immediately) Immediate = true;
            _kicked.TrySetResult();
            _kicked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }

    private sealed record Recovered(DateTime At, DateTime Since, int FailedAttempts);
}

/// <summary>
/// A run paused for its provider (runs.provider_wait_*). The state is everything the deferred loop keeps in memory
/// that durable rows do not already hold, so a resumed execution, in this process or after a restart, continues where
/// the paused one stopped: its counters, accumulated usage and the provider call's partial output.
/// </summary>
internal sealed record RunResumeState
{
    internal const int Version = 1;
    [JsonPropertyName("v")] public int V { get; init; } = Version;
    [JsonPropertyName("runSequence")] public int RunSequence { get; init; } = 1;
    [JsonPropertyName("toolSequence")] public int ToolSequence { get; init; }
    [JsonPropertyName("providerSteps")] public int ProviderSteps { get; init; }
    // Replies in a row whose tool calls could not run (BadToolCallStreak). The stored name is from when only calls written as text counted.
    [JsonPropertyName("textualCorrections")] public int BadToolCalls { get; init; }
    [JsonPropertyName("outputLimitRecoveries")] public int OutputLimitRecoveries { get; init; }
    // The final-reply notice (RunWorker.FinalReply: step limit or a cron run's time limit) is in the run's input.
    [JsonPropertyName("stepLimitNoticeSent")] public bool StepLimitNoticeSent { get; init; }
    // The empty-reasoning reseed in progress, so the resumed call is the identical request.
    [JsonPropertyName("retrySeed")] public int? RetrySeed { get; init; }
    [JsonPropertyName("usage")] public RunResumeUsage Usage { get; init; } = new();
    // No request of the run was sent yet, so its input still takes the events it was queued with.
    [JsonPropertyName("inputOpen")] public bool? InputOpen { get; init; }
    // Output the interrupted call streamed before its disconnect: shown while paused, continued or replaced on resume.
    [JsonPropertyName("partial")] public RunResumePartial? Partial { get; init; }
    // Set by the tracker when the run cannot resume (provider disabled, removed or changed): the worker ends it with this.
    [JsonPropertyName("failure")] public string? Failure { get; init; }

    internal static readonly JsonSerializerOptions Json = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    internal string Serialize() => JsonSerializer.Serialize(this, Json);

    // Our own row, but a corrupt or newer record must stop the run rather than resume it with invented counters.
    internal static RunResumeState Parse(string json)
    {
        RunResumeState? state;
        try { state = JsonSerializer.Deserialize<RunResumeState>(json, Json); }
        catch (JsonException exception) { throw new InvalidOperationException("The run's pause record is unreadable.", exception); }
        if (state is null || state.V != Version || state.RunSequence < 1 || state.ToolSequence < 0 || state.ProviderSteps < 0
            || state.BadToolCalls < 0 || state.OutputLimitRecoveries < 0 || state.Usage is null
            || state.Partial is { } partial && !partial.Valid || state.Failure is { Length: 0 or > 1000 })
            throw new InvalidOperationException("The run's pause record is invalid.");
        return state;
    }
}

internal sealed record RunResumeUsage
{
    [JsonPropertyName("prompt")] public long Prompt { get; init; }
    [JsonPropertyName("completion")] public long Completion { get; init; }
    [JsonPropertyName("cached")] public long Cached { get; init; }
    [JsonPropertyName("cacheWrite")] public long CacheWrite { get; init; }
    [JsonPropertyName("known")] public bool Known { get; init; } = true;
    [JsonPropertyName("cachedKnown")] public bool CachedKnown { get; init; } = true;
    [JsonPropertyName("cacheWriteKnown")] public bool CacheWriteKnown { get; init; } = true;
}

internal sealed record RunResumePartial
{
    [JsonPropertyName("content")] public string? Content { get; init; }
    [JsonPropertyName("reasoning")] public string? Reasoning { get; init; }
    // A tool call had started: the turn is regenerated, never continued.
    [JsonPropertyName("toolCallStarted")] public bool ToolCallStarted { get; init; }

    [JsonIgnore]
    internal bool Valid => (Content is null || TextBounds.IsPersistable(Content)
            && System.Text.Encoding.UTF8.GetByteCount(Content) <= HarnessProviderLimits.MaxAssistantContentBytes)
        && (Reasoning is null || TextBounds.IsPersistable(Reasoning)
            && System.Text.Encoding.UTF8.GetByteCount(Reasoning) <= HarnessProviderLimits.MaxReasoningContentBytes)
        && (!string.IsNullOrEmpty(Content) || !string.IsNullOrEmpty(Reasoning));

    // Continue only the visible reply: a provider cannot reopen a reasoning block, and a half-received call never ran.
    [JsonIgnore]
    internal bool Continuable => !ToolCallStarted && !string.IsNullOrWhiteSpace(Content);
}

/// <summary>The durable side of run pauses: schema 7's columns and table, and every statement that moves a run in or out of a pause.</summary>
internal static class RunProviderPauseStore
{
    // Schema 7. A paused run stays 'running' (its conversation stays busy: new input steers or queues exactly as for a
    // running turn) but no worker holds it: provider_wait_since is set. provider_wait_resume_at is set by the tracker when
    // the provider answers; RunWorker claims the run again from then. Leaving 'running' clears the columns (trigger), so
    // every terminal path (cancel, stop, disablement, deletion) ends a pause without knowing about it.
    internal const string SchemaSql = """
        ALTER TABLE runs ADD COLUMN IF NOT EXISTS provider_wait_since timestamp with time zone;
        ALTER TABLE runs ADD COLUMN IF NOT EXISTS provider_wait_resume_at timestamp with time zone;
        ALTER TABLE runs ADD COLUMN IF NOT EXISTS provider_wait_state jsonb;
        -- The channel notice a paused channel run posted (ChannelOutageNotices): kept after the pause ends, until the
        -- notice is removed, so a resume, an end or a restart never strands it.
        ALTER TABLE runs ADD COLUMN IF NOT EXISTS provider_wait_notice jsonb;
        DO $provider_wait$ BEGIN
            IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conrelid='runs'::regclass AND conname='runs_provider_wait_check') THEN
                ALTER TABLE runs ADD CONSTRAINT runs_provider_wait_check CHECK (
                    (provider_wait_since IS NULL) = (provider_wait_state IS NULL)
                    AND (provider_wait_since IS NULL OR status = 'running')
                    AND (provider_wait_resume_at IS NULL OR provider_wait_since IS NOT NULL)
                    AND (provider_wait_state IS NULL OR (jsonb_typeof(provider_wait_state) = 'object'
                        AND octet_length(provider_wait_state::text) <= 4194304))
                    AND (provider_wait_notice IS NULL OR (jsonb_typeof(provider_wait_notice) = 'object'
                        AND octet_length(provider_wait_notice::text) <= 4096)));
            END IF;
        END $provider_wait$;
        -- Every reader of paused runs is per owner (claim, resume, end, listing), oldest first.
        CREATE INDEX IF NOT EXISTS runs_provider_wait_idx ON runs (owner_user_id, created_at, id)
            WHERE provider_wait_since IS NOT NULL;
        CREATE INDEX IF NOT EXISTS runs_provider_wait_notice_idx ON runs (owner_user_id) WHERE provider_wait_notice IS NOT NULL;
        CREATE OR REPLACE FUNCTION harness_runs_end_provider_wait() RETURNS trigger LANGUAGE plpgsql AS $function$
        BEGIN
            NEW.provider_wait_since := NULL;
            NEW.provider_wait_resume_at := NULL;
            NEW.provider_wait_state := NULL;
            RETURN NEW;
        END $function$;
        DROP TRIGGER IF EXISTS runs_end_provider_wait ON runs;
        CREATE TRIGGER runs_end_provider_wait BEFORE UPDATE OF status ON runs
            FOR EACH ROW WHEN (NEW.status <> 'running' AND OLD.provider_wait_since IS NOT NULL)
            EXECUTE FUNCTION harness_runs_end_provider_wait();
        -- Instance state, no private content: which shared provider is down, since when, and its schedule.
        CREATE TABLE IF NOT EXISTS provider_outages (
            provider_id uuid PRIMARY KEY REFERENCES providers (id) ON DELETE CASCADE,
            since timestamp with time zone NOT NULL,
            next_attempt_at timestamp with time zone NOT NULL,
            failed_attempts integer NOT NULL CHECK (failed_attempts >= 0),
            failure text NOT NULL CHECK (char_length(failure) BETWEEN 1 AND 200)
        );
        """;

    internal static async Task<bool> PauseAsync(string connectionString, RunWorker.RunClaim claim, DateTime since,
        RunResumeState state, CancellationToken cancellationToken)
    {
        var sql = $"""
            UPDATE runs run SET provider_wait_since=@since, provider_wait_resume_at=NULL, provider_wait_state=@state::jsonb
            WHERE run.id=@id AND run.owner_user_id=@owner AND run.provider_wait_since IS NULL AND {RunWorker.ExecutionAuthoritySql};
            """;
        await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, claim.OwnerUserId, cancellationToken);
        await using var command = new NpgsqlCommand(sql, ownerDb.Connection);
        command.Parameters.AddWithValue("id", claim.Id);
        command.Parameters.AddWithValue("owner", claim.OwnerUserId);
        command.Parameters.AddWithValue("since", since);
        command.Parameters.AddWithValue("state", state.Serialize());
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    internal sealed record PausedRun(Guid Id, Guid OwnerUserId, Guid ConversationId, Guid ProviderId, string ProviderName,
        string ProviderType, string ProviderModel, DateTime Since, Guid? ParentConversationId, Guid? TeamConversationId,
        Guid? ChannelOriginEventId);

    internal static Task<IReadOnlyList<Guid>> OwnersAsync(string connectionString, CancellationToken cancellationToken) =>
        AccountDirectory.ReadAsync(connectionString, "SELECT id FROM harness_owners_with_paused_runs() AS id ORDER BY id", cancellationToken);

    // The columns PausedRun reads, from runs r and its subagent member.
    private const string PausedRunSql = """
        SELECT r.id, r.owner_user_id, r.conversation_id, r.provider_id, r.provider_name, r.provider_type, r.provider_model,
               r.provider_wait_since, task.parent_conversation_id, task.team_conversation_id, r.channel_origin_event_id
        FROM runs r LEFT JOIN team_members task ON task.conversation_id=r.conversation_id AND task.owner_user_id=r.owner_user_id
        """;

    private static PausedRun ReadPausedRun(NpgsqlDataReader reader) => new(reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(2),
        reader.GetGuid(3), reader.GetString(4), reader.GetString(5), reader.GetString(6), reader.GetDateTime(7),
        reader.IsDBNull(8) ? null : reader.GetGuid(8), reader.IsDBNull(9) ? null : reader.GetGuid(9),
        reader.IsDBNull(10) ? null : reader.GetGuid(10));

    // includeResuming: also the runs whose provider answered and that wait for a worker.
    internal static async Task<IReadOnlyList<PausedRun>> ListAsync(string connectionString, Guid ownerUserId, Guid? providerId,
        CancellationToken cancellationToken, bool includeResuming = false)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, ownerUserId, cancellationToken);
        await using var command = new NpgsqlCommand($"""
            {PausedRunSql}
            WHERE r.owner_user_id=@owner AND r.provider_wait_since IS NOT NULL AND (@resuming OR r.provider_wait_resume_at IS NULL)
              AND (@provider::uuid IS NULL OR r.provider_id=@provider)
            ORDER BY r.created_at, r.id;
            """, ownerDb.Connection);
        command.Parameters.AddWithValue("owner", ownerUserId);
        command.Parameters.AddWithValue("resuming", includeResuming);
        command.Parameters.AddWithValue("provider", NpgsqlDbType.Uuid, (object?)providerId ?? DBNull.Value);
        var runs = new List<PausedRun>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) runs.Add(ReadPausedRun(reader));
        return runs;
    }

    internal static async Task ResumeNowAsync(string connectionString, Guid ownerUserId, Guid[] runIds, CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, ownerUserId, cancellationToken);
        await using var command = new NpgsqlCommand("""
            UPDATE runs SET provider_wait_resume_at=clock_timestamp()
            WHERE owner_user_id=@owner AND id = ANY(@ids) AND provider_wait_since IS NOT NULL AND provider_wait_resume_at IS NULL;
            """, ownerDb.Connection);
        command.Parameters.AddWithValue("owner", ownerUserId);
        command.Parameters.AddWithValue("ids", runIds);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    // Paused runs of runIds that lost their execution authority while still 'running' become claimable now.
    internal static async Task<int> ResumeWithoutAuthorityAsync(string connectionString, Guid ownerUserId, Guid[] runIds,
        CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, ownerUserId, cancellationToken);
        await using var command = new NpgsqlCommand($"""
            UPDATE runs run SET provider_wait_resume_at=clock_timestamp()
            WHERE run.owner_user_id=@owner AND run.id = ANY(@ids) AND run.provider_wait_since IS NOT NULL
              AND run.provider_wait_resume_at IS NULL AND NOT ({RunWorker.ExecutionAuthoritySql});
            """, ownerDb.Connection);
        command.Parameters.AddWithValue("owner", ownerUserId);
        command.Parameters.AddWithValue("ids", runIds);
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>
    /// The provider answers again: each of the owner's runs paused for it becomes claimable, spread from rankOffset on.
    /// A run whose snapshot names the live row's type and model takes the live connection settings (base URL, request
    /// timeout, configuration), so a provider an Administrator moved resumes on its new address; a run whose type or model
    /// changed cannot continue its turn on another model and ends with a clear failure instead.
    /// </summary>
    internal static async Task<IReadOnlyList<PausedRun>> ResumeAsync(string connectionString, Guid ownerUserId, ProviderConfig live,
        int rankOffset, CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.BeginAsync(connectionString, ownerUserId, cancellationToken);
        var runs = new List<PausedRun>();
        await using (var select = new NpgsqlCommand($"""
            {PausedRunSql}
            WHERE r.owner_user_id=@owner AND r.provider_id=@provider AND r.provider_wait_since IS NOT NULL
              AND r.provider_wait_resume_at IS NULL
            ORDER BY r.created_at, r.id
            FOR NO KEY UPDATE OF r;
            """, ownerDb.Connection, ownerDb.Transaction))
        {
            select.Parameters.AddWithValue("owner", ownerUserId);
            select.Parameters.AddWithValue("provider", live.Id);
            await using var reader = await select.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken)) runs.Add(ReadPausedRun(reader));
        }
        for (var index = 0; index < runs.Count; index++)
        {
            var run = runs[index];
            var sameModel = run.ProviderType == live.Type && run.ProviderModel == live.Model;
            await using var update = new NpgsqlCommand(sameModel
                ? """
                  UPDATE runs SET provider_wait_resume_at=clock_timestamp() + @offset,
                      provider_base_url=@base_url, provider_request_timeout_seconds=@timeout,
                      provider_configuration=@configuration::jsonb
                  WHERE id=@id AND owner_user_id=@owner AND provider_wait_since IS NOT NULL;
                  """
                : """
                  UPDATE runs SET provider_wait_resume_at=clock_timestamp(),
                      provider_wait_state=jsonb_set(provider_wait_state, '{failure}', to_jsonb(@failure::text))
                  WHERE id=@id AND owner_user_id=@owner AND provider_wait_since IS NOT NULL;
                  """, ownerDb.Connection, ownerDb.Transaction);
            update.Parameters.AddWithValue("id", run.Id);
            update.Parameters.AddWithValue("owner", ownerUserId);
            if (sameModel)
            {
                update.Parameters.AddWithValue("offset", ProviderOutageSchedule.ResumeOffset(rankOffset + index));
                update.Parameters.AddWithValue("base_url", NpgsqlDbType.Text, (object?)live.BaseUrl?.AbsoluteUri ?? DBNull.Value);
                update.Parameters.AddWithValue("timeout", (int)live.RequestTimeout.TotalSeconds);
                update.Parameters.AddWithValue("configuration", live.ConfigurationJson);
            }
            else update.Parameters.AddWithValue("failure",
                $"{run.ProviderName} now serves another model or provider type, so this paused turn cannot continue; send the message again.");
            await update.ExecuteNonQueryAsync(cancellationToken);
        }
        await ownerDb.CommitAsync(cancellationToken);
        return runs;
    }

    /// <summary>The provider cannot be waited for any longer (disabled, removed): the owner's paused runs end with reason.</summary>
    internal static async Task<IReadOnlyList<Guid>> FailAsync(string connectionString, Guid ownerUserId, Guid providerId, string reason,
        CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, ownerUserId, cancellationToken);
        await using var command = new NpgsqlCommand("""
            UPDATE runs SET provider_wait_resume_at=clock_timestamp(),
                provider_wait_state=jsonb_set(provider_wait_state, '{failure}', to_jsonb(@failure::text))
            WHERE owner_user_id=@owner AND provider_id=@provider AND provider_wait_since IS NOT NULL AND provider_wait_resume_at IS NULL
            RETURNING conversation_id;
            """, ownerDb.Connection);
        command.Parameters.AddWithValue("owner", ownerUserId);
        command.Parameters.AddWithValue("provider", providerId);
        command.Parameters.AddWithValue("failure", reason);
        var conversations = new List<Guid>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) conversations.Add(reader.GetGuid(0));
        return conversations;
    }

    /// <summary>
    /// Paused runs a previous process left (startup): a run whose provider has a recorded outage keeps waiting for it,
    /// with that outage's schedule; one whose outage record is gone (it recovered just before the stop) is resumed now.
    /// Returns the outages to restore, with an owner each can be probed as.
    /// </summary>
    internal static async Task<IReadOnlyList<(ProviderOutageSnapshot Outage, Guid OwnerUserId)>> RecoverAsync(string connectionString,
        CancellationToken cancellationToken)
    {
        var outages = new Dictionary<Guid, ProviderOutageSnapshot>();
        await using (var connection = await SystemDb.OpenAsync(connectionString, cancellationToken))
        await using (var read = new NpgsqlCommand("""
            SELECT o.provider_id, p.name, o.since, o.next_attempt_at, o.failed_attempts, o.failure
            FROM provider_outages o JOIN providers p ON p.id=o.provider_id;
            """, connection))
        await using (var reader = await read.ExecuteReaderAsync(cancellationToken))
            while (await reader.ReadAsync(cancellationToken))
                outages[reader.GetGuid(0)] = new(reader.GetGuid(0), reader.GetString(1), reader.GetDateTime(2), reader.GetDateTime(3),
                    reader.GetInt32(4), reader.GetString(5));
        var restored = new Dictionary<Guid, (ProviderOutageSnapshot, Guid)>();
        foreach (var owner in await OwnersAsync(connectionString, cancellationToken))
        {
            await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, owner, cancellationToken);
            await using var command = new NpgsqlCommand("""
                UPDATE runs SET provider_wait_resume_at=clock_timestamp()
                WHERE owner_user_id=@owner AND provider_wait_since IS NOT NULL AND provider_wait_resume_at IS NULL
                  AND NOT (provider_id = ANY(@down));
                SELECT DISTINCT provider_id FROM runs
                WHERE owner_user_id=@owner AND provider_wait_since IS NOT NULL AND provider_wait_resume_at IS NULL;
                """, ownerDb.Connection);
            command.Parameters.AddWithValue("owner", owner);
            command.Parameters.AddWithValue("down", outages.Keys.ToArray());
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                if (outages.TryGetValue(reader.GetGuid(0), out var outage)) restored.TryAdd(outage.ProviderId, (outage, owner));
        }
        return [.. restored.Values];
    }
}

/// <summary>provider_outages, written through the instance connection (the rows hold no private content).</summary>
internal sealed class ProviderOutageStore(IConfiguration configuration) : IProviderOutageStore
{
    private readonly string _connectionString = ConfigurationValue.Required(configuration.GetConnectionString("Postgres"),
        "ConnectionStrings:Postgres");

    public async Task SaveAsync(ProviderOutageSnapshot outage, CancellationToken cancellationToken)
    {
        await using var connection = await SystemDb.OpenAsync(_connectionString, cancellationToken);
        await using var command = new NpgsqlCommand("""
            INSERT INTO provider_outages (provider_id, since, next_attempt_at, failed_attempts, failure)
            SELECT @provider, @since, @next, @failed, @failure WHERE EXISTS (SELECT 1 FROM providers WHERE id=@provider)
            ON CONFLICT (provider_id) DO UPDATE SET since=EXCLUDED.since, next_attempt_at=EXCLUDED.next_attempt_at,
                failed_attempts=EXCLUDED.failed_attempts, failure=EXCLUDED.failure;
            """, connection);
        command.Parameters.AddWithValue("provider", outage.ProviderId);
        command.Parameters.AddWithValue("since", outage.Since);
        command.Parameters.AddWithValue("next", outage.NextAttemptAt);
        command.Parameters.AddWithValue("failed", outage.FailedAttempts);
        command.Parameters.AddWithValue("failure", outage.Failure);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task DeleteAsync(Guid providerId, CancellationToken cancellationToken)
    {
        await using var connection = await SystemDb.OpenAsync(_connectionString, cancellationToken);
        await using var command = new NpgsqlCommand("DELETE FROM provider_outages WHERE provider_id=@provider", connection);
        command.Parameters.AddWithValue("provider", providerId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}

/// <summary>
/// GET /api/provider-outages: the shared providers that are down now (the tracker's state, no private content) and, for
/// each, the caller's own conversations whose run waits for it. The System status menu reads it when it opens.
/// </summary>
internal static class ProviderOutageEndpoints
{
    internal static void MapProviderOutages(this WebApplication app) =>
        app.MapGet("/api/provider-outages", ListAsync);

    private static async Task<IResult> ListAsync(ProviderOutageTracker tracker, IConfiguration configuration,
        CurrentIdentity currentIdentity, CancellationToken cancellationToken)
    {
        var outages = tracker.Current();
        var paused = outages.Count == 0 ? []
            : await RunProviderPauseStore.ListAsync(ConfigurationValue.Required(configuration.GetConnectionString("Postgres"),
                "ConnectionStrings:Postgres"), currentIdentity.User.Id, null, cancellationToken);
        return Results.Ok(outages.OrderBy(outage => outage.Since).ThenBy(outage => outage.ProviderId).Select(outage => new
        {
            providerId = outage.ProviderId,
            providerName = outage.ProviderName,
            since = new DateTimeOffset(outage.Since, TimeSpan.Zero),
            nextAttemptAt = new DateTimeOffset(outage.NextAttemptAt, TimeSpan.Zero),
            failedAttempts = outage.FailedAttempts,
            failure = outage.Failure,
            pausedConversationIds = paused.Where(run => run.ProviderId == outage.ProviderId)
                .Select(run => run.ConversationId).Distinct().ToArray()
        }).ToArray());
    }
}
