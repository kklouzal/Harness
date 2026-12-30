/// <summary>
/// How many runs may execute at once on each model server. Every server has its own places, so the runs queued for one never
/// hold up another's. A server gets the number its provider entry states (Requests at once; the smallest of the entries that
/// share it), else the number it reports (TensorFold's lanes, llama.cpp's slots), else <see cref="PerProvider"/>. vLLM reports
/// no number but what waits for it, so it gets <see cref="PerProvider"/> more runs than it has while nothing waits. A reported
/// number below <see cref="PerProvider"/> does not lower it: a run is not always generating, and such a server queues what it
/// cannot serve yet. Two providers for one HTTP server share its places; the native providers (Codex, Claude Code) of one kind
/// and owner are one account, and share its places.
/// <para>
/// Subagents may fill a server, but never keep the other runs (people's conversations and the main agent's own turns) waiting
/// behind a team: up to <see cref="PerProvider"/> of those (or the stated number, if smaller) start whatever subagents hold.
/// TensorFold serves them first too (subagent requests carry background priority).
/// </para>
/// <para>
/// A server that limits its rate (HTTP 429, or a native provider's usage or rate limit) gets an allowance: half the requests it
/// had, one more each time a request that started since then succeeds, until the limit is gone. No subagent starts beyond it or
/// before the server's Retry-After has passed, and the runs that already execute take turns with their requests
/// (<see cref="Place.EnterAsync"/>), people's first. While a provider is down (ProviderOutage.cs) no subagent starts on it.
/// </para>
/// <para>
/// The number is read in the background and only for a server that already runs <see cref="PerProvider"/> runs, so choosing the
/// next run never waits for a server; a changed reading wakes the worker that looks for work. A server that stops answering
/// keeps its last number while runs execute on it. Only RunWorker's one searching worker asks for room and takes places, so
/// the room it found is still there when it takes the place.
/// </para>
/// </summary>
internal sealed class RunProviderPlaces : IProviderOutageListener
{
    internal const int DefaultPerProvider = 4;
    internal static readonly TimeSpan ReadingLifetime = TimeSpan.FromSeconds(5);
    internal static readonly TimeSpan FailedReadingLifetime = TimeSpan.FromSeconds(30);
    internal static readonly TimeSpan ReadingTimeout = TimeSpan.FromSeconds(10);
    // Without a Retry-After: the wait after a first refusal, doubled for each further one in a row up to the bound.
    internal static readonly TimeSpan NativeLimitDelay = TimeSpan.FromSeconds(60);
    internal static readonly TimeSpan MaximumNativeLimitDelay = TimeSpan.FromMinutes(15);
    // How long an allowance stays at the most requests a rate limit let through before it grows past them again.
    internal static readonly TimeSpan CeilingLifetime = TimeSpan.FromSeconds(60);
    // How many refusals in a row of one run's request count as waiting for its turn (Call.Contended).
    internal const int MaximumContendedRefusals = 10;
    // A server without requests forgets its rate limit after this long.
    internal static readonly TimeSpan LimitLifetime = TimeSpan.FromMinutes(10);

    private readonly TensorFoldServerStatsReader _tensorFoldStats;
    private readonly LlamaCppRequestSlotResolver _llamaCppSlots;
    private readonly VllmLoadReader _vllmLoad;
    private readonly RunWorkerWakeSignal _wakeSignal;
    private readonly ProviderOutageTracker? _outages;
    private readonly ILogger<RunProviderPlaces> _logger;
    private readonly TimeProvider _clock;
    private readonly int _maximum;
    private readonly object _gate = new();
    // Only servers with a run, a reading in progress or a rate limit.
    private readonly Dictionary<string, Server> _servers = new(StringComparer.Ordinal);
    private int _running;

    public RunProviderPlaces(IConfiguration configuration, TensorFoldServerStatsReader tensorFoldStats,
        LlamaCppRequestSlotResolver llamaCppSlots, VllmLoadReader vllmLoad, RunWorkerWakeSignal wakeSignal,
        ILogger<RunProviderPlaces> logger, ProviderOutageTracker? outages = null, TimeProvider? timeProvider = null)
    {
        _tensorFoldStats = tensorFoldStats;
        _llamaCppSlots = llamaCppSlots;
        _vllmLoad = vllmLoad;
        _wakeSignal = wakeSignal;
        _logger = logger;
        _outages = outages;
        _clock = timeProvider ?? TimeProvider.System;
        _maximum = RunWorker.ReadMaxConcurrency(configuration);
        PerProvider = ReadPerProvider(configuration);
        outages?.AddListener(this);
    }

    internal int PerProvider { get; }

    internal static int ReadPerProvider(IConfiguration configuration) =>
        RunWorker.ReadConcurrency(configuration, "RunWorker:ConcurrencyPerProvider", DefaultPerProvider);

    /// <summary>
    /// Which runs may start on the provider's server now. <paramref name="stated"/> is its Requests at once. A reading this
    /// starts ends with <paramref name="lifetime"/>.
    /// </summary>
    internal RunRoom RoomFor(ProviderConfig provider, CancellationToken lifetime, int? stated = null)
    {
        var key = ServerKey(provider);
        var down = _outages?.IsDown(provider.Id) == true;
        lock (_gate)
        {
            if (!_servers.TryGetValue(key, out var server)) return down ? RunRoom.Conversations : RunRoom.Any;
            server.Stated = stated;
            ExpireLimitLocked(server);
            var served = ServedLocked(provider.Type, server);
            // A run that is not a subagent's starts even while the server refuses requests: a person's message then waits its
            // turn, or shows that the provider is down or what it answered, instead of standing in the queue without a word.
            var others = Math.Min(PerProvider, served);
            var subagents = !down && server.Running < Math.Min(served, server.Allowance ?? served) && BlockedLocked(server) == TimeSpan.Zero;
            if (server.Running < others) return subagents ? RunRoom.Any : RunRoom.Conversations;
            if (provider.Type == ProviderTypes.ClaudeCode && server.Running >= ClaudeCodeSettings.MaximumSessions) return RunRoom.None;
            // The installation's last places are for servers that run fewer, so one large server cannot take them all, and as
            // many before them are for runs that are not a subagent's.
            var last = Math.Min(PerProvider, _maximum / 8);
            if (_running >= _maximum - last) return RunRoom.None;
            RefreshLocked(key, server, provider, lifetime);
            var free = server.Running < served && !server.HeldForMemory;
            if (free && subagents && _running < _maximum - 2 * last) return RunRoom.Any;
            return free || server.Running - server.Subagents < others ? RunRoom.Conversations : RunRoom.None;
        }
    }

    /// <summary>Takes a place for a claimed run; disposing it frees the place, once.</summary>
    internal Place Take(ProviderConfig provider, bool subagent)
    {
        var key = ServerKey(provider);
        lock (_gate)
        {
            if (!_servers.TryGetValue(key, out var server)) _servers.Add(key, server = new());
            server.Running++;
            if (subagent) server.Subagents++;
            _running++;
            return new Place(this, key, server, provider, subagent);
        }
    }

    /// <summary>
    /// A background job's request (memory, skills, feedback: not a run's) was refused for the rate. Only such jobs wait then, for
    /// the server's Retry-After, else 1 minute, doubled for each further refusal up to 15: it may well go on serving people's
    /// requests, and says so to them itself when it does not.
    /// </summary>
    internal void BackgroundRefused(ProviderConfig provider, TimeSpan? retryAfter)
    {
        var key = ServerKey(provider);
        TimeSpan delay;
        lock (_gate)
        {
            if (!_servers.TryGetValue(key, out var server)) _servers.Add(key, server = new());
            var now = _clock.GetUtcNow();
            if (now - server.BackgroundUntil > ProviderOutageSchedule.RecoveryGrace) server.BackgroundRefusals = 0;
            // Jobs refused side by side are one refusal.
            else if (now < server.BackgroundUntil && retryAfter is null) return;
            delay = LimitDelay(NativeLimitDelay, MaximumNativeLimitDelay, server.BackgroundRefusals++, retryAfter);
            if (now + delay > server.BackgroundUntil) server.BackgroundUntil = now + delay;
        }
        if (_logger.IsEnabled(LogLevel.Information))
            _logger.LogInformation("Provider {Provider} refused a background request for its rate; the next one in {DelaySeconds:F0} s",
                provider.Name, delay.TotalSeconds);
    }

    /// <summary>The server asked for a wait, or refused a background request not long ago: background work waits.</summary>
    internal bool HoldsBackground(ProviderConfig provider)
    {
        lock (_gate)
            return _servers.TryGetValue(ServerKey(provider), out var server)
                && (BlockedLocked(server) > TimeSpan.Zero || _clock.GetUtcNow() < server.BackgroundUntil);
    }

    /// <summary>
    /// Why background work leaves the server to its runs for now: they take turns within its rate limit, use all of its
    /// Requests at once, or leave no llama.cpp slot free that a subagent's request could take.
    /// </summary>
    internal async Task<string?> BackgroundBusyReasonAsync(ProviderConfig provider, CancellationToken cancellationToken)
    {
        var slots = provider.Type == ProviderTypes.LlamaCpp ? await SlotsAsync(provider, cancellationToken) : null;
        lock (_gate)
        {
            if (!_servers.TryGetValue(ServerKey(provider), out var server)) return null;
            ExpireLimitLocked(server);
            return server.Allowance is { } allowance ? $"a rate limit of {allowance} requests at once"
                : server.Stated is { } stated && server.Calls >= stated ? $"{server.Calls} of its {stated} requests at once in use"
                : slots is { } count && (server.WaitingSubagents.Count > 0 || SlotsFullLocked(server, count)) ? $"none of its {count} slots free" : null;
        }
    }

    /// <summary>
    /// Counts a background job's request to a llama.cpp server until it is disposed, so subagents and other jobs do not queue
    /// there behind it; null for any other server.
    /// </summary>
    internal IDisposable? BeginBackground(ProviderConfig provider)
    {
        if (provider.Type != ProviderTypes.LlamaCpp) return null;
        var key = ServerKey(provider);
        lock (_gate)
        {
            if (!_servers.TryGetValue(key, out var server)) _servers.Add(key, server = new());
            server.BackgroundCalls++;
            return new BackgroundCall(this, key, server);
        }
    }

    private sealed class BackgroundCall(RunProviderPlaces places, string key, Server server) : IDisposable
    {
        private bool _ended;

        public void Dispose()
        {
            lock (places._gate)
            {
                if (_ended) return;
                _ended = true;
                server.BackgroundCalls--;
                SignalLocked(server);
                places.ForgetLocked(key, server);
            }
        }
    }

    /// <summary>Joins the readings still in progress, once the lifetime they were started for has ended.</summary>
    internal Task SettleAsync()
    {
        lock (_gate) return Task.WhenAll(_servers.Values.Select(server => server.Reading).OfType<Task>());
    }

    /// <summary>The model server a provider's runs execute on: one HTTP address, or one native account.</summary>
    internal static string ServerKey(ProviderConfig provider) => provider.BaseUrl is null
        ? $"{provider.Type} {provider.OwnerUserId:N}"
        : provider.Type + " " + (provider.Type == ProviderTypes.TensorFold ? TensorFoldEndpoint.Root(provider) : provider.BaseUrl).AbsoluteUri;

    // Runs waiting for their turn at a provider that went down pause instead (EnterAsync).
    Task IProviderOutageListener.OutageChangedAsync(ProviderOutageSnapshot outage, CancellationToken cancellationToken)
    {
        lock (_gate) foreach (var server in _servers.Values) SignalLocked(server);
        return Task.CompletedTask;
    }

    // RunProviderPauses wakes the worker, for the subagents that stayed queued too.
    Task IProviderOutageListener.ProviderRecoveredAsync(Guid providerId, ProviderConfig live, CancellationToken cancellationToken) =>
        Task.CompletedTask;

    Task IProviderOutageListener.ProviderGoneAsync(Guid providerId, string reason, CancellationToken cancellationToken) => Task.CompletedTask;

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
        ExpireLimitLocked(server);
        if (server.Running == 0 && server.BackgroundCalls == 0 && server.Reading is null && server.Allowance is null && BlockedLocked(server) == TimeSpan.Zero
            && _clock.GetUtcNow() - server.BackgroundUntil > ProviderOutageSchedule.RecoveryGrace) _servers.Remove(key);
    }

    // What the server serves at once as far as Harness knows, before a rate limit.
    private int ServedLocked(string type, Server server)
    {
        var served = server.Stated ?? Math.Max(server.Reported ?? 0, PerProvider);
        return type == ProviderTypes.ClaudeCode ? Math.Min(served, ClaudeCodeSettings.MaximumRequestsAtOnce) : served;
    }

    private void RefreshLocked(string key, Server server, ProviderConfig provider, CancellationToken lifetime)
    {
        if (provider.Type is not (ProviderTypes.TensorFold or ProviderTypes.LlamaCpp or ProviderTypes.Vllm) || provider.BaseUrl is null
            // A stated number needs no reading, except for TensorFold's memory hold.
            || server.Stated is not null && provider.Type != ProviderTypes.TensorFold
            || server.Reading is not null
            || server.ReadAt is { } readAt && _clock.GetElapsedTime(readAt) < server.Lifetime) return;
        server.Reading = ReadAsync(key, server, provider, lifetime);
    }

    // Never throws: a server that cannot say keeps the number it has.
    private async Task ReadAsync(string key, Server server, ProviderConfig provider, CancellationToken lifetime)
    {
        await Task.Yield(); // Started under the lock.
        var reported = (Known: false, Requests: (int?)null, HeldForMemory: false);
        VllmLoad? load = null;
        try
        {
            using var deadline = new CancellationTokenSource(ReadingTimeout, _clock);
            using var reading = CancellationTokenSource.CreateLinkedTokenSource(lifetime, deadline.Token);
            if (provider.Type == ProviderTypes.TensorFold)
            {
                var stats = await _tensorFoldStats.ReadAsync(provider, reading.Token);
                if (stats.Availability is TensorFoldStatsAvailability.Available or TensorFoldStatsAvailability.Unsupported)
                    reported = (true, stats.Stats?.Lanes, stats.Stats?.HeldForMemory == true);
            }
            else if (provider.Type == ProviderTypes.Vllm)
            {
                load = await _vllmLoad.ReadAsync(provider, reading.Token);
                reported = (true, null, false);
            }
            else reported = (true, await _llamaCppSlots.GetTotalSlotsAsync(provider, reading.Token), false);
        }
        catch (Exception exception)
        {
            if (_logger.IsEnabled(LogLevel.Debug))
                _logger.LogDebug(exception, "Provider {Provider} did not report how many requests it serves at once", provider.Name);
        }
        bool numberChanged, changed;
        lock (_gate)
        {
            // Nothing waits: a few more than it has now, so the next reading shows whether it serves those too. The runs count,
            // not the requests it runs: a run in a tool will ask again. While requests wait, it keeps what it has.
            if (load is not null)
                reported = load.Waiting == 0 ? reported with { Requests = server.Running + PerProvider }
                    : reported with { Requests = server.Reported, HeldForMemory = true };
            numberChanged = reported.Known && server.Reported != reported.Requests;
            changed = numberChanged || server.HeldForMemory != reported.HeldForMemory;
            if (reported.Known) server.Reported = reported.Requests;
            server.HeldForMemory = reported.HeldForMemory;
            server.ReadAt = _clock.GetTimestamp();
            server.Lifetime = reported.Known ? ReadingLifetime : FailedReadingLifetime;
            server.Reading = null;
            ForgetLocked(key, server);
        }
        if (load is not null)
        {
            if (changed && _logger.IsEnabled(LogLevel.Debug))
                _logger.LogDebug("Provider {Provider} runs {Running} requests and {Waiting} wait; up to {Runs} runs execute on it",
                    provider.Name, load.Running, load.Waiting, Math.Max(reported.Requests ?? 0, PerProvider));
        }
        else if (numberChanged && _logger.IsEnabled(LogLevel.Information))
            _logger.LogInformation("Provider {Provider} serves {Requests} requests at once; up to {Runs} runs execute on it",
                provider.Name, reported.Requests?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "an unreported number of",
                Math.Max(reported.Requests ?? 0, PerProvider));
        if (changed) _wakeSignal.Signal();
    }

    // The slots of a llama.cpp server, which each of its requests asks for anyway; null when it does not say.
    private async Task<int?> SlotsAsync(ProviderConfig provider, CancellationToken cancellationToken)
    {
        try
        {
            using var deadline = new CancellationTokenSource(ReadingTimeout, _clock);
            using var reading = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
            return await _llamaCppSlots.GetTotalSlotsAsync(provider, reading.Token);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            if (_logger.IsEnabled(LogLevel.Debug))
                _logger.LogDebug(exception, "Provider {Provider} did not report how many requests it serves at once", provider.Name);
            return null;
        }
    }

    // Whether another request of a subagent or a background job would wait at llama.cpp, which serves in the order of arrival,
    // so before a person's. Of two slots, those have one to themselves (LlamaCppRequestSlotResolver).
    private static bool SlotsFullLocked(Server server, int slots) => slots == 2
        ? server.SubagentCalls + server.BackgroundCalls > 0 : server.Calls + server.BackgroundCalls >= slots;

    private TimeSpan BlockedLocked(Server server)
    {
        var left = server.BlockedUntil - _clock.GetUtcNow();
        return left > TimeSpan.Zero ? left : TimeSpan.Zero;
    }

    private void ExpireLimitLocked(Server server)
    {
        if (server.Allowance is not null && server.Calls == 0 && BlockedLocked(server) == TimeSpan.Zero
            && _clock.GetUtcNow() - (server.BlockedUntil > server.LimitedAt ? server.BlockedUntil : server.LimitedAt) > LimitLifetime)
            server.Allowance = null;
    }

    // The provider refused a request for its rate. epoch: the server's state when that request started, so the refusals of one
    // burst halve the allowance once; each of the others still shows how many requests the server let through. A request that
    // is not one of the server's Calls has no epoch: many runs prepare their turns side by side, and their refusals are one.
    private void LimitLocked(Server server, ProviderConfig provider, int? epoch, TimeSpan? retryAfter)
    {
        var now = _clock.GetUtcNow();
        var sent = Math.Max(1, epoch is null ? server.Running : server.Calls);
        var accepted = Math.Max(1, sent - 1);
        var lowered = server.Allowance is null
            || (epoch is { } started ? started >= server.LimitEpoch : now - server.LimitedAt > ProviderTransientRetry.BaseDelay);
        if (lowered)
        {
            server.Allowance = Math.Max(1, Math.Min(server.Allowance ?? int.MaxValue, sent) / 2);
            server.Ceiling = accepted;
            server.Refusals++;
            server.LimitedAt = now;
            server.LimitEpoch = ++server.Epoch;
        }
        else if (epoch is not null)
        {
            server.Allowance = Math.Min(server.Allowance!.Value, accepted);
            server.Ceiling = Math.Min(server.Ceiling, accepted);
        }
        var (first, most) = ProviderScope.IsNative(provider.Type) ? (NativeLimitDelay, MaximumNativeLimitDelay)
            : (ProviderTransientRetry.BaseDelay, ProviderTransientRetry.MaxBackoff);
        var delay = LimitDelay(first, most, server.Refusals - 1, retryAfter);
        if (now + delay > server.BlockedUntil) server.BlockedUntil = now + delay;
        if (lowered && _logger.IsEnabled(LogLevel.Warning))
            _logger.LogWarning("Provider {Provider} limits its rate; at most {Allowance} requests at once, the next in {DelaySeconds:F0} s, until it accepts more",
                provider.Name, server.Allowance, delay.TotalSeconds);
    }

    // The server's Retry-After, else the first wait, doubled for each refusal before this one.
    private static TimeSpan LimitDelay(TimeSpan first, TimeSpan most, int refusals, TimeSpan? retryAfter) =>
        retryAfter is { } asked && asked > TimeSpan.Zero
            ? asked < ProviderOutageSchedule.MaximumRetryAfter ? asked : ProviderOutageSchedule.MaximumRetryAfter
            : TimeSpan.FromTicks(Math.Min(first.Ticks << Math.Min(refusals, 8), most.Ticks));

    // One more request at once for each round trip that succeeds, but past what a rate limit let through only after a while.
    private void AcceptLocked(Server server, ProviderConfig provider, int epoch)
    {
        server.Successes++;
        server.Refusals = 0;
        if (server.Allowance is not { } allowance || epoch != server.Epoch
            || allowance >= server.Ceiling && _clock.GetUtcNow() - server.LimitedAt < CeilingLifetime) return;
        server.Epoch++;
        server.Allowance = allowance + 1 >= Math.Max(ServedLocked(provider.Type, server), server.Running) ? null : allowance + 1;
    }

    private static void SignalLocked(Server server)
    {
        if (server.Changed is not { } changed) return;
        server.Changed = null;
        changed.TrySetResult();
    }

    private sealed class Server
    {
        internal int Running;
        internal int Subagents;
        internal int? Stated;
        internal int? Reported;
        internal bool HeldForMemory;
        internal long? ReadAt;
        internal TimeSpan Lifetime;
        internal Task? Reading;
        // The requests of its runs in progress, and those that wait for their turn while the server is rate limited.
        internal int Calls;
        internal int SubagentCalls;
        // The requests of background jobs in progress, for llama.cpp only: they are no run's, and no rate limit counts them.
        internal int BackgroundCalls;
        internal readonly LinkedList<Place> WaitingOthers = new();
        internal readonly LinkedList<Place> WaitingSubagents = new();
        internal TaskCompletionSource? Changed;
        // The rate limit: null while there is none.
        internal int? Allowance;
        internal int Ceiling;
        internal int Epoch;
        internal int LimitEpoch;
        internal int Refusals;
        internal long Successes;
        internal DateTimeOffset LimitedAt;
        internal DateTimeOffset BlockedUntil;
        // Refusals of background jobs, which hold back only those.
        internal int BackgroundRefusals;
        internal DateTimeOffset BackgroundUntil;
    }

    /// <summary>One run's place on its server, which also orders the run's requests while the server limits its rate.</summary>
    internal sealed class Place : IDisposable
    {
        private readonly RunProviderPlaces _places;
        private readonly string _key;
        private readonly Server _server;
        private readonly ProviderConfig _provider;
        private readonly bool _subagent;
        private long? _successesAtRefusal;
        private int _contendedRefusals;
        private int _released;

        internal Place(RunProviderPlaces places, string key, object server, ProviderConfig provider, bool subagent)
        {
            _places = places;
            _key = key;
            _server = (Server)server;
            _provider = provider;
            _subagent = subagent;
        }

        /// <summary>
        /// Waits for this run's turn to send its provider a request: at once, unless the server limits its rate. Then it waits
        /// out the server's Retry-After and for one of the allowed places; runs that are not a subagent's go first, and up to
        /// <see cref="PerProvider"/> of their requests do not wait for subagents'. A subagent's request also waits for a free
        /// llama.cpp slot, because that server serves in the order of arrival. A provider that is down, or that asked for
        /// a longer wait than a run stays active for, throws <see cref="ProviderHeldException"/> before anything is sent.
        /// A native provider's turn is not held back: a person sees what the provider answers.
        /// </summary>
        internal async ValueTask<Call> EnterAsync(CancellationToken cancellationToken)
        {
            var native = ProviderScope.IsNative(_provider.Type);
            var waiting = _subagent ? _server.WaitingSubagents : _server.WaitingOthers;
            LinkedListNode<Place>? turn = null;
            var slots = _subagent && _provider.Type == ProviderTypes.LlamaCpp ? await _places.SlotsAsync(_provider, cancellationToken) : null;
            try
            {
                while (true)
                {
                    Task changed;
                    TimeSpan blocked;
                    lock (_places._gate)
                    {
                        if (_places._outages?.Get(_provider.Id) is { } outage) throw new ProviderHeldException(outage);
                        blocked = native ? TimeSpan.Zero : _places.BlockedLocked(_server);
                        if (blocked > ProviderTransientRetry.MaxRetryAfter && _places._outages is not null) throw new ProviderHeldException(blocked);
                        if (native || blocked == TimeSpan.Zero && MayCallLocked(turn, slots))
                        {
                            _server.Calls++;
                            if (_subagent) _server.SubagentCalls++;
                            return new Call(this, _server.Epoch);
                        }
                        turn ??= waiting.AddLast(this);
                        changed = (_server.Changed ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
                    }
                    try
                    {
                        await changed.WaitAsync(blocked > TimeSpan.Zero ? blocked : Timeout.InfiniteTimeSpan, _places._clock, cancellationToken);
                    }
                    catch (TimeoutException) { } // The server's wait is over.
                }
            }
            finally
            {
                if (turn is not null)
                    lock (_places._gate)
                    {
                        waiting.Remove(turn);
                        SignalLocked(_server);
                    }
            }
        }

        private bool MayCallLocked(LinkedListNode<Place>? turn, int? slots)
        {
            if (slots is { } count && SlotsFullLocked(_server, count)) return false;
            if (_subagent && _server.WaitingOthers.Count > 0
                || (_subagent ? _server.WaitingSubagents : _server.WaitingOthers).First is { } first && first != turn) return false;
            return _server.Allowance is not { } allowance || _server.Calls < allowance
                || !_subagent && _server.Calls - _server.SubagentCalls < Math.Min(_places.PerProvider, allowance);
        }

        /// <summary>A request outside <see cref="EnterAsync"/> (a token count, the model list) was refused for the rate.</summary>
        internal void Refused(TimeSpan? retryAfter)
        {
            lock (_places._gate)
                _places.LimitLocked(_server, _provider, epoch: null, retryAfter);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0) _places.Release(_key, _server, _subagent);
        }

        /// <summary>One request in progress; disposing it lets the next one go, once.</summary>
        internal sealed class Call(Place place, int epoch) : IDisposable
        {
            private bool _ended;

            /// <summary>
            /// The refused request met a server that is busy, not down: it served another since this run's last refusal. Only so
            /// often in a row: a request too large for the account's limit is refused each time, however many others are served.
            /// </summary>
            internal bool Contended { get; private set; }

            /// <summary>Awaits the request and records what it says about the server's rate; <paramref name="call"/> is null without places.</summary>
            internal static async Task<T> ObserveAsync<T>(Call? call, Task<T> request)
            {
                if (call is null) return await request;
                try
                {
                    var result = await request;
                    call.Accepted();
                    return result;
                }
                catch (Exception exception)
                {
                    // An answer cut at the output limit is an answer.
                    if (exception is IHarnessCompletionLimitFailure) call.Accepted();
                    else if (RateLimitOf(exception) is { } limit) call.Refused(limit.RetryAfter);
                    throw;
                }
            }

            private void Accepted()
            {
                lock (place._places._gate)
                {
                    place._successesAtRefusal = null;
                    place._contendedRefusals = 0;
                    place._places.AcceptLocked(place._server, place._provider, epoch);
                }
            }

            private void Refused(TimeSpan? retryAfter)
            {
                lock (place._places._gate)
                {
                    Contended = place._successesAtRefusal is { } successes && place._server.Successes != successes
                        && ++place._contendedRefusals <= MaximumContendedRefusals;
                    place._successesAtRefusal = place._server.Successes;
                    place._places.LimitLocked(place._server, place._provider, epoch, retryAfter);
                }
            }

            public void Dispose()
            {
                lock (place._places._gate)
                {
                    if (_ended) return;
                    _ended = true;
                    place._server.Calls--;
                    if (place._subagent) place._server.SubagentCalls--;
                    SignalLocked(place._server);
                }
            }
        }
    }

    private static ProviderTransientRetry.Failure? RateLimitOf(Exception exception) => NativeRateLimitException.Find(exception) is { } native
        ? new(ProviderTransientRetry.FailureKind.RateLimited, null, native.RetryAfter)
        : ProviderTransientRetry.Classify(exception, providerDeadlineExpired: false) is
        { Kind: ProviderTransientRetry.FailureKind.RateLimited } limited ? limited : null;
}

/// <summary>
/// A run's request was not sent, because its provider is down (<see cref="Outage"/>) or asked for a longer wait. The run pauses.
/// </summary>
internal sealed class ProviderHeldException : Exception
{
    internal ProviderHeldException(ProviderOutageSnapshot outage) : base($"{outage.ProviderName} is down.") => Outage = outage;

    internal ProviderHeldException(TimeSpan retryAfter) : base("The provider asked to wait before the next request.") =>
        Failure = new(ProviderTransientRetry.FailureKind.RateLimited, 429, retryAfter);

    internal ProviderOutageSnapshot? Outage { get; }
    internal ProviderTransientRetry.Failure? Failure { get; }
}

/// <summary>Which runs a model server has a place for.</summary>
internal enum RunRoom
{
    None,
    /// <summary>Runs of conversations that are not a subagent's.</summary>
    Conversations,
    Any
}
