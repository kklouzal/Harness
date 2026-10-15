internal enum BackgroundProviderWorkload
{
    SkillLearning,
    GoalLedger,
    MemoryCuration,
    MemoryMaintenance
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
internal sealed class BackgroundProviderLoadGate(
    TensorFoldServerStatsReader statsReader,
    ILogger<BackgroundProviderLoadGate> logger,
    TimeProvider? timeProvider = null)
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

// Dispatch was deferred for provider load: the caller returns its job to pending.
internal sealed class ProviderLoadDeferredException()
    : Exception("Background work was deferred while its provider reported load.");
