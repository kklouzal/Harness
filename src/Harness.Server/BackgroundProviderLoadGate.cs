internal enum BackgroundProviderWorkload
{
    SkillLearning,
    GoalLedger,
    MemoryCuration,
    MemoryMaintenance,
    ActiveMemoryCalibration,
    FeedbackCuration
}

// Decides whether discretionary background work may dispatch to its provider now.
// Only TensorFold reports load (TensorFoldServerStats.BusyReason); any other provider,
// a server without statistics, or unknown load admits. Foreground runs and work a
// run or user is waiting for (in-run compaction and observation, manual compaction,
// subagent turns) never ask, so this can only delay autonomous background jobs.
//
// Deferral is bounded per (server, workload), where the server is the stats
// reader's root, so distinct servers never share or reset one window: when a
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
// the outage, not each worker's failure hold, decides when the work runs again.
internal sealed class BackgroundProviderLoadGate(
    TensorFoldServerStatsReader statsReader,
    ILogger<BackgroundProviderLoadGate> logger,
    TimeProvider? timeProvider = null,
    ProviderOutageTracker? outages = null)
{
    internal static readonly TimeSpan MaximumDeferral = TimeSpan.FromMinutes(10);
    // Callers recheck a deferred job after about this long (skill learning's
    // existing deferral interval); a longer silence ends the deferral window.
    internal static readonly TimeSpan RecheckDelay = TimeSpan.FromSeconds(30);
    internal static readonly TimeSpan WindowGap = TimeSpan.FromMinutes(2);
    internal const int MaximumTrackedWindows = 256;

    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;
    private readonly object gate = new();
    private readonly Dictionary<(string Root, BackgroundProviderWorkload Workload), Window> windows = [];

    internal async Task<bool> TryAdmitAsync(ProviderConfig provider, BackgroundProviderWorkload workload,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(provider);
        if (!Enum.IsDefined(workload)) throw new ArgumentOutOfRangeException(nameof(workload));
        if (outages?.IsDown(provider.Id) == true) return false;
        if (provider.Type != ProviderTypes.TensorFold) return true;
        var reading = await statsReader.ReadAsync(provider, cancellationToken);
        var load = reading.Stats?.BusyReason();
        var root = TensorFoldEndpoint.Root(provider);
        var server = root.GetLeftPart(UriPartial.Authority);
        var key = (root.AbsoluteUri, workload);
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
                logger.LogInformation("Deferring background {Workload} on TensorFold {Server}: it reports {Load}; rechecking about every {RecheckSeconds} s for at most {MaximumMinutes} min",
                    workload, server, load, RecheckDelay.TotalSeconds, MaximumDeferral.TotalMinutes);
                break;
            case Decision.Resumed when logger.IsEnabled(LogLevel.Information):
                logger.LogInformation("Resuming background {Workload} on TensorFold {Server} after {DeferredSeconds:F0} s of load deferral",
                    workload, server, deferred.TotalSeconds);
                break;
            case Decision.Bounded when logger.IsEnabled(LogLevel.Warning):
                logger.LogWarning("Admitting one background {Workload} job on TensorFold {Server} after {DeferredMinutes:F1} min of deferral although it reports {Load}",
                    workload, server, deferred.TotalMinutes, load);
                break;
        }
        return decision is Decision.Admitted or Decision.Resumed or Decision.Bounded;
    }

    /// <summary>
    /// A background job's own provider call failed. When the failure means the provider is down (connection, HTTP 5xx
    /// or 429; a timeout is not, since background calls legitimately wait behind foreground work), the shared tracker
    /// records it and the caller defers the job as for load (no attempt, error or hold is recorded).
    /// </summary>
    internal async Task<bool> DeferForOutageAsync(ProviderConfig? provider, Guid ownerUserId, Exception exception,
        CancellationToken cancellationToken)
    {
        if (outages is null || provider is null || !ProviderOutageSchedule.Participates(provider.Type)
            || cancellationToken.IsCancellationRequested
            || BackgroundOutage(exception) is not { } failure) return false;
        await outages.ReportAsync(provider, ownerUserId, failure, cancellationToken);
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
