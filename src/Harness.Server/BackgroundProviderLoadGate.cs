internal enum BackgroundProviderWorkload
{
    SkillLearning,
    MemoryCuration,
    MemoryMaintenance,
    ActiveMemoryCalibration,
    FeedbackCuration,
    Heartbeat
}

// Decides whether discretionary background work may dispatch to its provider now.
// TensorFold reports load (TensorFoldServerStats.BusyReason), and RunProviderPlaces knows of any
// provider whether its runs take turns within a rate limit or use all of its Requests at once,
// and of llama.cpp whether a slot is free, by the rule its subagents' requests wait by;
// a server without statistics or unknown load admits. Foreground runs and work a
// run or user is waiting for (in-run compaction, manual compaction,
// subagent turns) never ask, so this can only delay autonomous background jobs.
//
// Deferral is bounded per (server, workload), where the server is RunProviderPlaces'
// key (the stats reader's root), so distinct servers never share or reset one window: when a
// workload has been deferred continuously for MaximumDeferral, one job is
// admitted anyway and the window restarts, so each workload still dispatches at
// least one job per window under sustained load. Admitted jobs carry priority
// "background", so TensorFold keeps serving foreground requests first. Load
// readings are advisory and up to TensorFoldServerStatsReader.AvailableLifetime
// old; TensorFold admission decides.
//
// A provider that is down (ProviderOutageTracker, any shared provider type) defers
// the work too, unbounded: nothing is sent to it until its tracker's probe sees it
// answer, and a recheck is an in-memory read. A job whose own call finds the
// provider down reports it (DeferForOutageAsync) and is deferred the same way, so
// the outage, not each worker's failure hold, decides when the work runs again. A job that
// is refused for the provider's rate (HTTP 429) opens no outage, because the provider may go on
// serving people: only background work then waits (RunProviderPlaces.BackgroundRefused).
internal sealed class BackgroundProviderLoadGate(
    TensorFoldServerStatsReader statsReader,
    ILogger<BackgroundProviderLoadGate> logger,
    TimeProvider? timeProvider = null,
    ProviderOutageTracker? outages = null,
    RunProviderPlaces? places = null)
{
    internal static readonly TimeSpan MaximumDeferral = TimeSpan.FromMinutes(10);
    // Callers recheck a deferred job after about this long (skill learning's
    // existing deferral interval); a longer silence ends the deferral window.
    internal static readonly TimeSpan RecheckDelay = TimeSpan.FromSeconds(30);
    internal static readonly TimeSpan WindowGap = TimeSpan.FromMinutes(2);
    internal const int MaximumTrackedWindows = 256;

    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;
    private readonly object gate = new();
    private readonly Dictionary<(string Server, BackgroundProviderWorkload Workload), Window> windows = [];

    internal async Task<bool> TryAdmitAsync(ProviderConfig provider, BackgroundProviderWorkload workload,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(provider);
        if (!Enum.IsDefined(workload)) throw new ArgumentOutOfRangeException(nameof(workload));
        if (outages?.IsDown(provider.Id) == true || places?.HoldsBackground(provider) == true) return false;
        var load = provider.Type == ProviderTypes.TensorFold
            ? (await statsReader.ReadAsync(provider, cancellationToken)).Stats?.BusyReason() : null;
        if (load is null && places is not null) load = await places.BackgroundBusyReasonAsync(provider, cancellationToken);
        var name = provider.Type == ProviderTypes.TensorFold ? "TensorFold" : provider.Name;
        var server = provider.BaseUrl?.GetLeftPart(UriPartial.Authority);
        var key = (RunProviderPlaces.ServerKey(provider), workload);
        Decision decision;
        TimeSpan deferred = default;
        lock (gate)
        {
            // Windows are monotonic durations: a wall-clock step neither stretches
            // nor shortens the deferral bound. Read under the lock, so window
            // timestamps never move backwards between concurrent callers.
            var now = clock.GetTimestamp();
            // Every outcome but a continued deferral ends the current window.
            var open = windows.Remove(key, out var window)
                && clock.GetElapsedTime(window.LastDeferredAt, now) <= WindowGap;
            if (open) deferred = clock.GetElapsedTime(window!.Since, now);
            if (load is null) decision = open ? Decision.Resumed : Decision.Admitted;
            else if (!open)
            {
                Track(key, new(now, now));
                decision = Decision.Deferring;
            }
            else if (deferred >= MaximumDeferral) decision = Decision.Bounded;
            else
            {
                windows[key] = window! with { LastDeferredAt = now };
                decision = Decision.Deferred;
            }
        }
        // Transitions only: a long busy period logs its start and its end or bound,
        // not every recheck.
        switch (decision)
        {
            case Decision.Deferring when logger.IsEnabled(LogLevel.Information):
                logger.LogInformation("Deferring background {Workload} on {Provider} {Server}: it reports {Load}; rechecking about every {RecheckSeconds} s for at most {MaximumMinutes} min",
                    workload, name, server, load, RecheckDelay.TotalSeconds, MaximumDeferral.TotalMinutes);
                break;
            case Decision.Resumed when logger.IsEnabled(LogLevel.Information):
                logger.LogInformation("Resuming background {Workload} on {Provider} {Server} after {DeferredSeconds:F0} s of load deferral",
                    workload, name, server, deferred.TotalSeconds);
                break;
            case Decision.Bounded when logger.IsEnabled(LogLevel.Warning):
                logger.LogWarning("Admitting one background {Workload} job on {Provider} {Server} after {DeferredMinutes:F1} min of deferral although it reports {Load}",
                    workload, name, server, deferred.TotalMinutes, load);
                break;
        }
        return decision is Decision.Admitted or Decision.Resumed or Decision.Bounded;
    }

    /// <summary>To hold while an admitted job's model request runs (<see cref="RunProviderPlaces.BeginBackground"/>).</summary>
    internal IDisposable? BeginRequest(ProviderConfig provider) => places?.BeginBackground(provider);

    /// <summary>
    /// A background job's own provider call failed. When the failure means the provider is down (connection, HTTP 5xx;
    /// a timeout is not, since background calls legitimately wait behind foreground work), the shared tracker records it;
    /// a refusal for the rate (HTTP 429) holds back only background work. Either way the caller defers the job as for load
    /// (no attempt, error or hold is recorded).
    /// </summary>
    internal async Task<bool> DeferForOutageAsync(ProviderConfig? provider, Guid ownerUserId, Exception exception,
        CancellationToken cancellationToken)
    {
        if (outages is null || provider is null || !ProviderOutageSchedule.Participates(provider.Type)
            || cancellationToken.IsCancellationRequested
            || BackgroundOutage(exception) is not { } failure) return false;
        if (failure.Kind == ProviderTransientRetry.FailureKind.RateLimited && places is not null)
            places.BackgroundRefused(provider, failure.RetryAfter);
        else await outages.ReportAsync(provider, ownerUserId, failure, cancellationToken);
        return true;
    }

    internal static ProviderTransientRetry.Failure? BackgroundOutage(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (ProviderTransientRetry.Classify(current, providerDeadlineExpired: false)
                is { Kind: not ProviderTransientRetry.FailureKind.Timeout } failure)
                return failure;
            // A raw transport failure some background callers see unwrapped.
            if (current is HttpRequestException { StatusCode: null } && ProviderTransientRetry.IsUnreachable(current))
                return new(ProviderTransientRetry.FailureKind.Connection, null, null);
        }
        return null;
    }

    private void Track((string, BackgroundProviderWorkload) key, Window window)
    {
        if (windows.Count >= MaximumTrackedWindows)
            windows.Remove(windows.MinBy(item => item.Value.LastDeferredAt).Key);
        windows[key] = window;
    }

    private enum Decision { Admitted, Resumed, Deferring, Deferred, Bounded }

    // TimeProvider.GetTimestamp values.
    private sealed record Window(long Since, long LastDeferredAt);
}

// Dispatch was deferred for provider load or a provider outage: the caller returns its job to pending.
internal class ProviderLoadDeferredException(string message = "Background work was deferred while its provider reported load.")
    : Exception(message);

internal sealed class ProviderOutageDeferredException()
    : ProviderLoadDeferredException("Background work was deferred while its provider is down.");
