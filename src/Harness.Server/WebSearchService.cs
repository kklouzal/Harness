using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

internal sealed record WebSearchAvailability(string State, DateTimeOffset? CheckedAt, string? Detail, DateTimeOffset? RetryAt);
internal sealed record WebSearchSettingsResponse(WebSearchSettingsView Settings, WebSearchAvailability Availability);

internal sealed class WebSearchService
{
    // A wave of one run brings up to eight searches, and several runs (subagents) search at once.
    internal const int MaximumWaiting = 64;
    internal const int MaximumCacheEntries = 128;
    internal const int MaximumCacheBytes = 2 * 1024 * 1024;
    internal static readonly TimeSpan CacheLifetime = TimeSpan.FromMinutes(15);
    internal static readonly TimeSpan OperationTimeout = TimeSpan.FromSeconds(20);
    // What the provider's burst is counted over: the only policy read is one of a second (BraveSearchClient.Rates).
    private static readonly TimeSpan RateWindow = TimeSpan.FromSeconds(1);
    private readonly WebSearchSettingsStore store;
    private readonly BraveSearchClient client;
    private readonly TimeProvider clock;
    // One search at a time waits for room at the provider, in order; searches that have it run together.
    private readonly SemaphoreSlim admission = new(1, 1);
    private readonly object sync = new();
    private readonly Dictionary<string, Cached> cache = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Rate> rates = new(StringComparer.Ordinal);
    private readonly Dictionary<Guid, Observed> observations = [];
    // The searches under way by cache key: an equal one waits for its result instead of sending the same request.
    private readonly Dictionary<string, TaskCompletionSource> searching = new(StringComparer.Ordinal);
    private int cacheBytes;
    private int waiting;
    private long admissions;
    private volatile int concurrentRequests = 1;

    public WebSearchService(WebSearchSettingsStore store, BraveSearchClient client, TimeProvider clock)
    { this.store = store; this.client = client; this.clock = clock; }

    /// <summary>How many searches the provider's last answer allows at once; one until an answer reported its limit.</summary>
    internal int ConcurrentRequests => concurrentRequests;

    internal Task<WebSearchSettingsResponse> SettingsAsync(Guid owner, CancellationToken token) =>
        store.ReadAndUseAsync(config => Public(owner, config), token);

    internal async Task<WebSearchSettingsResponse> UpdateAsync(WebSearchSettingsUpdate update, CancellationToken token)
    {
        var saved = await store.UpdateAsync(update, token, () =>
        {
            // The configuration is the instance's, so a change invalidates every owner's results and observations.
            lock (sync)
            {
                foreach (var key in cache.Keys.ToArray()) RemoveCache(key);
                observations.Clear();
                concurrentRequests = 1;
            }
        });
        return new(saved, new(saved.KeyConfigured ? saved.Enabled ? "configured" : "disabled" : "unconfigured", null, null, null));
    }

    internal async Task<WebSearchSettingsResponse> TestAsync(Guid owner, Guid revision, CancellationToken token)
    {
        // The request itself records its result. Re-recording an older test's
        // failure after the gate is released could overwrite a newer observation.
        // Keep the final configuration read inside the same operation deadline.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(OperationTimeout);
        try
        {
            _ = await ExecuteAsync(owner, new("Brave Search API", Count: 1, Refresh: true), deadline.Token, testRevision: revision);
            return await WithCurrentAsync(revision, config => Public(owner, config), deadline.Token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            throw new WebSearchException("timeout", "The Web Search test did not complete within its 20-second deadline. No successful test is being claimed; an admitted remote request may have consumed quota.");
        }
    }

    internal async Task<string> ExecuteAsync(Guid owner, WebSearchTool.Arguments args, CancellationToken token, Guid? testRevision = null)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(OperationTimeout);
        var ct = deadline.Token;
        long? order = null;
        var admitted = false;
        string? cacheKey = null;
        TaskCompletionSource? own = null;
        WebSearchConfiguration? config = null;
        void RecordFailure(WebSearchException failure)
        {
            // Outcomes are ordered by admission. A rejected stale/cache-only or
            // pre-admission operation must not overwrite a newer configuration's
            // observed request result.
            if (order is { } admittedAs && config is not null && failure.Code != "settings_changed")
                Observe(owner, config.Revision, admittedAs, failure.Code, failure.Message, failure.RetryAt);
        }
        if (Interlocked.Increment(ref waiting) > MaximumWaiting)
        {
            Interlocked.Decrement(ref waiting);
            throw new WebSearchException("busy", "Web Search has reached its bounded queue allowance. Let existing searches finish before making another request.");
        }
        try
        {
            config = await store.ReadAsync(ct);
            ValidateEnabled(config, testRevision);
            cacheKey = CacheKey(owner, config, args);
            if (testRevision is null)
            {
                WebSearchResult? cached;
                while (EqualSearch(cacheKey, args.Refresh, out cached, out own) is { } earlier) await earlier.WaitAsync(ct);
                if (cached is not null)
                    return await WithCurrentAsync(config.Revision, _ => BraveSearchResults.Serialize(cached with { Cached = true }), ct);
            }
            var rate = RateOf(config.Key!);
            await admission.WaitAsync(ct);
            try
            {
                lock (sync) order = ++admissions;
                // Waiting does not authorize an old key/configuration: it is checked before the first external write, and again
                // before publishing a result.
                while (true)
                {
                    await RequireCurrent(config.Revision, ct);
                    ct.ThrowIfCancellationRequested();
                    if (RoomAt(rate, out var wait) is not { } answered) break;
                    try { await answered.WaitAsync(wait, clock, ct); }
                    catch (TimeoutException) { }
                }
            }
            finally { admission.Release(); }
            admitted = true;
            var counted = true;
            WebSearchResult result;
            try
            {
                result = await client.SearchAsync(config, args, clock, observation =>
                {
                    counted = false;
                    Answered(rate, observation);
                }, ct);
            }
            finally
            {
                // No answer: the request may have reached the provider until now.
                if (counted) Answered(rate, null);
            }
            ct.ThrowIfCancellationRequested();
            var text = BraveSearchResults.Serialize(result);
            if (Encoding.UTF8.GetByteCount(text) > WebSearchTool.MaximumResultBytes) throw BraveSearchResults.Protocol();
            return await WithCurrentAsync(config.Revision, _ =>
            {
                if (testRevision is null) Cache(cacheKey, result, text);
                Observe(owner, config.Revision, order!.Value, "available", testRevision is not null ? "Explicit test succeeded for this saved configuration." : "A search succeeded for this saved configuration.", null);
                return text;
            }, ct);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            var failure = new WebSearchException("timeout", admitted
                ? "Web Search exceeded its 20-second deadline. No usable result was obtained; the remote request may already have consumed quota."
                : "Web Search exceeded its 20-second deadline before remote admission. No search request was sent.");
            RecordFailure(failure);
            throw failure;
        }
        catch (OperationCanceledException)
        {
            // SocketsHttpHandler's shorter connect timeout (or another transport
            // cancellation) may throw without cancelling either Harness token.
            // Do not let that cancel the foreground run as if the user stopped it.
            var failure = new WebSearchException("transport_unavailable",
                "The Web Search transport did not complete. No usable result was obtained; a remotely received request may have consumed quota.");
            RecordFailure(failure);
            throw failure;
        }
        catch (WebSearchException failure)
        {
            RecordFailure(failure);
            throw;
        }
        // InvalidData and InvalidOperation: a body that is not what its Content-Encoding says (gzip and deflate, and Brotli).
        catch (Exception failure) when (failure is HttpRequestException or IOException or JsonException or FormatException
            or InvalidDataException or InvalidOperationException)
        {
            var safe = new WebSearchException(failure is HttpRequestException or IOException ? "transport_unavailable" : "invalid_response",
                "Web Search did not obtain a usable response. Check service availability before retrying; a remotely received request may have consumed quota.");
            RecordFailure(safe);
            throw safe; // intentionally no sensitive transport message/InnerException
        }
        finally
        {
            if (own is not null)
            {
                lock (sync) searching.Remove(cacheKey!);
                own.SetResult();
            }
            Interlocked.Decrement(ref waiting);
        }
    }

    // The equal search to wait for, if any. Otherwise either its result is known, or this call sends the request itself and
    // `own` tells the ones after it. A refresh always sends its own.
    private Task? EqualSearch(string key, bool refresh, out WebSearchResult? cached, out TaskCompletionSource? own)
    {
        own = null;
        lock (sync)
        {
            cached = refresh ? null : CachedResult(key);
            if (cached is not null) return null;
            if (searching.TryGetValue(key, out var other)) return refresh ? null : other.Task;
            searching[key] = own = new(TaskCreationOptions.RunContinuationsAsynchronously);
            return null;
        }
    }
    private Rate RateOf(string key)
    {
        var credential = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
        lock (sync)
        {
            if (!rates.TryGetValue(credential, out var rate))
            {
                if (rates.Count >= 64) rates.Remove(rates.MinBy(item => item.Value.LastUsed).Key);
                rates[credential] = rate = new();
            }
            rate.LastUsed = clock.GetTimestamp();
            return rate;
        }
    }
    // Takes a place at the provider and returns null, or returns what to wait for: an answer, for at most `wait`. The provider
    // counts a request at some moment between its sending and its answer. So while the requests under way and those answered
    // within the last second are together no more than the burst, no second at the provider ever holds more than the burst.
    private Task? RoomAt(Rate rate, out TimeSpan wait)
    {
        lock (sync)
        {
            // Spacing and reset windows are monotonic deadlines (a wall-clock step must neither
            // extend nor shorten them); wall time only renders the displayed retry_at.
            var now = clock.GetTimestamp();
            if (rate.BlockedUntil > now)
            {
                wait = rate.BlockedUntil == long.MaxValue ? TimeSpan.MaxValue : clock.GetElapsedTime(now, rate.BlockedUntil);
                if (wait > TimeSpan.FromSeconds(2))
                    throw new WebSearchException("rate_limited", "The Brave credential is in a reported rate/quota reset window. Respect retry_at rather than repeating the search.",
                        BraveSearchClient.RetryAt(clock.GetUtcNow(), wait));
                return rate.Answered.Task;
            }
            while (rate.AnsweredAt.TryPeek(out var past) && clock.GetElapsedTime(past, now) >= RateWindow) rate.AnsweredAt.Dequeue();
            wait = rate.AnsweredAt.TryPeek(out var oldest) ? RateWindow - clock.GetElapsedTime(oldest, now) : Timeout.InfiniteTimeSpan;
            if (rate.InFlight + rate.AnsweredAt.Count >= rate.Burst) return rate.Answered.Task;
            rate.InFlight++;
            return null;
        }
    }
    private void Answered(Rate rate, BraveRateObservation? observation)
    {
        lock (sync)
        {
            var now = clock.GetTimestamp();
            rate.InFlight--;
            rate.AnsweredAt.Enqueue(now);
            if (observation is not null)
            {
                // Answers arrive in any order, so one without a block does not lift another's.
                if (observation.BlockedFor is { } blocked) rate.BlockedUntil = Math.Max(rate.BlockedUntil, Deadline(now, blocked));
                concurrentRequests = rate.Burst = observation.Burst;
            }
            rate.Answered.SetResult();
            rate.Answered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }

    private WebSearchSettingsResponse Public(Guid owner, WebSearchConfiguration configuration)
    {
        WebSearchAvailability status;
        lock (sync)
        {
            status = observations.TryGetValue(owner, out var observed) && observed.Revision == configuration.Revision
                ? observed.Status : new(configuration.Key is null ? "unconfigured" : configuration.Preferences.Enabled ? "configured" : "disabled", null, null, null);
        }
        // Availability is the outcome of an actual request; enabled is separate.
        return new(configuration.Public(), status);
    }
    private void Observe(Guid owner, Guid revision, long order, string state, string detail, DateTimeOffset? retryAt)
    {
        lock (sync)
        {
            // Searches overlap, and an earlier one may end last.
            if (observations.TryGetValue(owner, out var newer) && newer.Order > order) return;
            if (observations.Count >= 64 && !observations.ContainsKey(owner))
                observations.Remove(observations.MinBy(item => item.Value.Status.CheckedAt).Key);
            observations[owner] = new(revision, order, new(state, clock.GetUtcNow(), detail, retryAt));
        }
    }
    private Task RequireCurrent(Guid revision, CancellationToken token) =>
        WithCurrentAsync(revision, static _ => true, token);

    // The operation read `revision` from the file at its start; the store rereads it only if it no longer holds that
    // revision as the one it confirmed (a replacement, or a failure, since).
    private Task<T> WithCurrentAsync<T>(Guid revision, Func<WebSearchConfiguration, T> consume, CancellationToken token) =>
        store.ReadAndUseAsync(revision, config =>
        {
            if (config.Revision != revision) throw Changed();
            return consume(config);
        }, token);
    private static void ValidateEnabled(WebSearchConfiguration config, Guid? testRevision)
    {
        if (testRevision is { } revision && revision != config.Revision) throw Changed();
        if (config.Key is null) throw new WebSearchException("not_configured", "An Administrator must configure a Brave API key in Settings → Web Search. Agents cannot provide or discover this credential.");
        if (!config.Preferences.Enabled && testRevision is null) throw new WebSearchException("disabled", "Web Search is disabled. An Administrator can enable it in Settings → Web Search; do not repeat this call while disabled.");
    }
    private static WebSearchException Changed() => new("settings_changed", "Web Search configuration changed during this operation. Its result was not published or cached. Reload current settings before deliberately trying again.");
    internal static string CacheKey(Guid owner, WebSearchConfiguration config, WebSearchTool.Arguments args) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            version = 1,
            owner,
            config.Revision,
            args.Query,
            args.Count,
            args.Page,
            args.Freshness,
            args.Spellcheck,
            country = args.Country ?? config.Preferences.Country,
            language = args.Language ?? config.Preferences.Language,
            config.Preferences.SafeSearch
        })));
    // A monotonic deadline from timestamp; a delay beyond a year (TimeSpan.MaxValue) never ends.
    private long Deadline(long timestamp, TimeSpan delay) => delay > TimeSpan.FromDays(366)
        ? long.MaxValue : timestamp + (long)(delay.TotalSeconds * clock.TimestampFrequency);
    private WebSearchResult? CachedResult(string key)
    {
        lock (sync)
        {
            if (!cache.TryGetValue(key, out var item)) return null;
            if (clock.GetElapsedTime(item.StoredAt) >= CacheLifetime) { RemoveCache(key); return null; }
            return item.Result;
        }
    }
    private void Cache(string key, WebSearchResult result, string serialized)
    {
        var bytes = Encoding.UTF8.GetByteCount(serialized);
        if (bytes > WebSearchTool.MaximumResultBytes) return;
        lock (sync)
        {
            foreach (var expired in cache.Where(item => clock.GetElapsedTime(item.Value.StoredAt) >= CacheLifetime).Select(item => item.Key).ToArray()) RemoveCache(expired);
            RemoveCache(key);
            while (cache.Count >= MaximumCacheEntries || cacheBytes + bytes > MaximumCacheBytes)
                RemoveCache(cache.MinBy(item => item.Value.StoredAt).Key);
            cache[key] = new(clock.GetTimestamp(), result, bytes); cacheBytes += bytes;
        }
    }
    private void RemoveCache(string key) { if (cache.Remove(key, out var old)) cacheBytes -= old.Bytes; }
    // The owner is part of the key (CacheKey), so one owner never reads another's results. StoredAt is a
    // monotonic timestamp (clock.GetTimestamp), so expiry ignores wall-clock steps.
    private sealed record Cached(long StoredAt, WebSearchResult Result, int Bytes);
    private sealed record Observed(Guid Revision, long Order, WebSearchAvailability Status);
    // Monotonic timestamps (clock.GetTimestamp); long.MaxValue is an indefinite block.
    private sealed class Rate
    {
        internal long BlockedUntil = long.MinValue;
        internal long LastUsed;
        // Requests the provider takes in a second, as its last answer reported.
        internal int Burst = 1;
        internal int InFlight;
        // When the requests of the last second were answered.
        internal readonly Queue<long> AnsweredAt = new();
        internal TaskCompletionSource Answered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
