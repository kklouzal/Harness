/// <summary>
/// How many runs may execute at once on each model server. Every server has its own places, so the runs queued for one never
/// hold up another's, and a server that reports how many requests it serves side by side (TensorFold's lanes, llama.cpp's
/// slots) gets that many. One that reports fewer, or nothing, gets <see cref="PerProvider"/>: a run is not always
/// generating, and such a server queues what it cannot serve yet. Two providers for one HTTP server share its places; a
/// native provider (Codex, Claude Code) is one account and has its own.
/// <para>
/// Subagents may fill a server, but never keep the other runs (people's conversations and the main agent's own turns) waiting
/// behind a team: up to <see cref="PerProvider"/> of those start whatever subagents hold. TensorFold serves them first too
/// (subagent requests carry background priority).
/// </para>
/// <para>
/// The number is read in the background and only for a server that already runs <see cref="PerProvider"/> runs, so choosing the
/// next run never waits for a server; a changed reading wakes the worker that looks for work. A server that stops answering
/// keeps its last number while runs execute on it. Only RunWorker's one searching worker asks for room and takes places, so
/// the room it found is still there when it takes the place.
/// </para>
/// </summary>
internal sealed class RunProviderPlaces(
    IConfiguration configuration,
    TensorFoldServerStatsReader tensorFoldStats,
    LlamaCppRequestSlotResolver llamaCppSlots,
    RunWorkerWakeSignal wakeSignal,
    ILogger<RunProviderPlaces> logger,
    TimeProvider? timeProvider = null)
{
    internal const int DefaultPerProvider = 4;
    internal static readonly TimeSpan ReadingLifetime = TimeSpan.FromSeconds(5);
    internal static readonly TimeSpan FailedReadingLifetime = TimeSpan.FromSeconds(30);
    internal static readonly TimeSpan ReadingTimeout = TimeSpan.FromSeconds(10);

    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;
    private readonly int _maximum = RunWorker.ReadMaxConcurrency(configuration);
    private readonly object _gate = new();
    // Only servers with a run or a reading in progress.
    private readonly Dictionary<string, Server> _servers = new(StringComparer.Ordinal);
    private int _running;

    internal int PerProvider { get; } = ReadPerProvider(configuration);

    internal static int ReadPerProvider(IConfiguration configuration) =>
        RunWorker.ReadConcurrency(configuration, "RunWorker:ConcurrencyPerProvider", DefaultPerProvider);

    /// <summary>Which runs may start on the provider's server now. A reading this starts ends with <paramref name="lifetime"/>.</summary>
    internal RunRoom RoomFor(ProviderConfig provider, CancellationToken lifetime)
    {
        var key = KeyOf(provider);
        lock (_gate)
        {
            if (!_servers.TryGetValue(key, out var server) || server.Running < PerProvider) return RunRoom.Any;
            // The installation's last places are for servers that run fewer, so one large server cannot take them all, and as
            // many before them are for runs that are not a subagent's.
            var last = Math.Min(PerProvider, _maximum / 8);
            if (_running >= _maximum - last) return RunRoom.None;
            RefreshLocked(key, server, provider, lifetime);
            var free = server.Running < Math.Max(server.Reported ?? 0, PerProvider) && !server.HeldForMemory;
            if (free && _running < _maximum - 2 * last) return RunRoom.Any;
            return free || server.Running - server.Subagents < PerProvider ? RunRoom.Conversations : RunRoom.None;
        }
    }

    /// <summary>Takes a place for a claimed run; disposing it frees the place, once.</summary>
    internal IDisposable Take(ProviderConfig provider, bool subagent)
    {
        var key = KeyOf(provider);
        lock (_gate)
        {
            if (!_servers.TryGetValue(key, out var server)) _servers.Add(key, server = new());
            server.Running++;
            if (subagent) server.Subagents++;
            _running++;
            return new Place(this, key, server, subagent);
        }
    }

    /// <summary>Joins the readings still in progress, once the lifetime they were started for has ended.</summary>
    internal Task SettleAsync()
    {
        lock (_gate) return Task.WhenAll(_servers.Values.Select(server => server.Reading).OfType<Task>());
    }

    private void Release(string key, Server server, bool subagent)
    {
        lock (_gate)
        {
            _running--;
            server.Running--;
            if (subagent) server.Subagents--;
            ForgetLocked(key, server);
        }
    }

    private void ForgetLocked(string key, Server server)
    {
        if (server.Running == 0 && server.Reading is null) _servers.Remove(key);
    }

    private static string KeyOf(ProviderConfig provider) => provider.BaseUrl is null
        ? provider.Id.ToString("N")
        : provider.Type + " " + (provider.Type == ProviderTypes.TensorFold ? TensorFoldEndpoint.Root(provider) : provider.BaseUrl).AbsoluteUri;

    private void RefreshLocked(string key, Server server, ProviderConfig provider, CancellationToken lifetime)
    {
        if (provider.Type is not (ProviderTypes.TensorFold or ProviderTypes.LlamaCpp) || provider.BaseUrl is null
            || server.Reading is not null
            || server.ReadAt is { } readAt && _clock.GetElapsedTime(readAt) < server.Lifetime) return;
        server.Reading = ReadAsync(key, server, provider, lifetime);
    }

    // Never throws: a server that cannot say keeps the number it has.
    private async Task ReadAsync(string key, Server server, ProviderConfig provider, CancellationToken lifetime)
    {
        await Task.Yield(); // Started under the lock.
        var reported = (Known: false, Requests: (int?)null, HeldForMemory: false);
        try
        {
            using var deadline = new CancellationTokenSource(ReadingTimeout, _clock);
            using var reading = CancellationTokenSource.CreateLinkedTokenSource(lifetime, deadline.Token);
            if (provider.Type == ProviderTypes.TensorFold)
            {
                var stats = await tensorFoldStats.ReadAsync(provider, reading.Token);
                if (stats.Availability is TensorFoldStatsAvailability.Available or TensorFoldStatsAvailability.Unsupported)
                    reported = (true, stats.Stats?.Lanes, stats.Stats?.HeldForMemory == true);
            }
            else reported = (true, await llamaCppSlots.GetTotalSlotsAsync(provider, reading.Token), false);
        }
        catch (Exception exception)
        {
            if (logger.IsEnabled(LogLevel.Debug))
                logger.LogDebug(exception, "Provider {Provider} did not report how many requests it serves at once", provider.Name);
        }
        bool numberChanged, changed;
        lock (_gate)
        {
            numberChanged = reported.Known && server.Reported != reported.Requests;
            changed = numberChanged || server.HeldForMemory != reported.HeldForMemory;
            if (reported.Known) server.Reported = reported.Requests;
            server.HeldForMemory = reported.HeldForMemory;
            server.ReadAt = _clock.GetTimestamp();
            server.Lifetime = reported.Known ? ReadingLifetime : FailedReadingLifetime;
            server.Reading = null;
            ForgetLocked(key, server);
        }
        if (numberChanged && logger.IsEnabled(LogLevel.Information))
            logger.LogInformation("Provider {Provider} serves {Requests} requests at once; up to {Runs} runs execute on it",
                provider.Name, reported.Requests?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "an unreported number of",
                Math.Max(reported.Requests ?? 0, PerProvider));
        if (changed) wakeSignal.Signal();
    }

    private sealed class Server
    {
        internal int Running;
        internal int Subagents;
        internal int? Reported;
        internal bool HeldForMemory;
        internal long? ReadAt;
        internal TimeSpan Lifetime;
        internal Task? Reading;
    }

    private sealed class Place(RunProviderPlaces places, string key, Server server, bool subagent) : IDisposable
    {
        private int _released;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0) places.Release(key, server, subagent);
        }
    }
}

/// <summary>Which runs a model server has a place for.</summary>
internal enum RunRoom
{
    None,
    /// <summary>Runs of conversations that are not a subagent's.</summary>
    Conversations,
    Any
}
