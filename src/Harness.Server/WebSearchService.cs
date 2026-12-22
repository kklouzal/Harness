using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

internal sealed record WebSearchAvailability(string State, DateTimeOffset? CheckedAt, string? Detail, DateTimeOffset? RetryAt);
internal sealed record WebSearchSettingsResponse(WebSearchSettingsView Settings, WebSearchAvailability Availability);

internal sealed class WebSearchService
{
    internal const int MaximumWaiting = 16;
    internal const int MaximumCacheEntries = 128;
    internal const int MaximumCacheBytes = 2 * 1024 * 1024;
    internal static readonly TimeSpan CacheLifetime = TimeSpan.FromMinutes(15);
    internal static readonly TimeSpan OperationTimeout = TimeSpan.FromSeconds(20);
    private readonly WebSearchSettingsStore store;
    private readonly BraveSearchClient client;
    private readonly TimeProvider clock;
    private readonly SemaphoreSlim network = new(1, 1);
    private readonly object sync = new();
    private readonly Dictionary<string, Cached> cache = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Rate> rates = new(StringComparer.Ordinal);
    private readonly Dictionary<Guid, Observed> observations = [];
    private int cacheBytes;
    private int waiting;

    public WebSearchService(WebSearchSettingsStore store, BraveSearchClient client, TimeProvider clock)
    { this.store = store; this.client = client; this.clock = clock; }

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
        var entered = false;
        var admitted = false;
        WebSearchConfiguration? config = null;
        void RecordFailure(WebSearchException failure)
        {
            // Network-lane outcomes are ordered. A rejected stale/cache-only or
            // pre-admission operation must not overwrite a newer configuration's
            // observed request result after its own lane was released.
            if (entered && config is not null && failure.Code != "settings_changed")
                Observe(owner, config.Revision, failure.Code, failure.Message, failure.RetryAt);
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
            var cacheKey = CacheKey(owner, config, args);
            if (testRevision is null && !args.Refresh && CachedResult(cacheKey) is { } immediate)
            {
                return await WithCurrentAsync(config.Revision,
                    _ => BraveSearchResults.Serialize(immediate with { Cached = true }), ct);
            }
            await network.WaitAsync(ct);
            entered = true;
            // Admission wait does not authorize an old key/configuration. Check
            // before the first external write and again before publishing a result.
            await RequireCurrent(config.Revision, ct);
            ValidateEnabled(config, testRevision);
            if (testRevision is null && !args.Refresh && CachedResult(cacheKey) is { } completedWhileWaiting)
            {
                return await WithCurrentAsync(config.Revision,
                    _ => BraveSearchResults.Serialize(completedWhileWaiting with { Cached = true }), ct);
            }
            var credential = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(config.Key!)));
            Rate rate;
            lock (sync)
            {
                if (!rates.TryGetValue(credential, out rate!))
                {
                    if (rates.Count >= 64) rates.Remove(rates.MinBy(item => item.Value.LastUsed).Key);
                    rates[credential] = rate = new();
                }
                rate.LastUsed = clock.GetTimestamp();
            }
            // Spacing and reset windows are monotonic deadlines (a wall-clock step must neither
            // extend nor shorten them); wall time only renders the displayed retry_at.
            var now = clock.GetTimestamp();
            var notBefore = Math.Max(rate.BlockedUntil ?? long.MinValue, rate.Next);
            var wait = notBefore <= now ? TimeSpan.Zero
                : notBefore == long.MaxValue ? TimeSpan.MaxValue : clock.GetElapsedTime(now, notBefore);
            if (wait > TimeSpan.FromSeconds(2))
                throw new WebSearchException("rate_limited", "The Brave credential is in a reported rate/quota reset window. Respect retry_at rather than repeating the search.",
                    BraveSearchClient.RetryAt(clock.GetUtcNow(), wait));
            if (wait > TimeSpan.Zero) await Task.Delay(wait, clock, ct);
            await RequireCurrent(config.Revision, ct);
            ct.ThrowIfCancellationRequested();
            admitted = true;
            rate.Next = Deadline(clock.GetTimestamp(), TimeSpan.FromSeconds(rate.IntervalSeconds));
            var result = await client.SearchAsync(config, args, clock, observation =>
            {
                var received = clock.GetTimestamp();
                rate.BlockedUntil = observation.BlockedFor is { } blocked ? Deadline(received, blocked) : null;
                rate.IntervalSeconds = observation.MinimumIntervalSeconds;
                // Gate remains held; other agents cannot burst through this window.
                rate.Next = Deadline(received, TimeSpan.FromSeconds(observation.MinimumIntervalSeconds));
            }, ct);
            ct.ThrowIfCancellationRequested();
            var text = BraveSearchResults.Serialize(result);
            if (Encoding.UTF8.GetByteCount(text) > WebSearchTool.MaximumResultBytes) throw BraveSearchResults.Protocol();
            return await WithCurrentAsync(config.Revision, _ =>
            {
                if (testRevision is null) Cache(cacheKey, result, text);
                Observe(owner, config.Revision, "available", testRevision is not null ? "Explicit test succeeded for this saved configuration." : "A search succeeded for this saved configuration.", null);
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
        // InvalidData and InvalidOperation: a body its Content-Encoding does not describe, and a JSON string with half a surrogate pair.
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
            if (entered) network.Release();
            Interlocked.Decrement(ref waiting);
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
    private void Observe(Guid owner, Guid revision, string state, string detail, DateTimeOffset? retryAt)
    {
        lock (sync)
        {
            if (observations.Count >= 64 && !observations.ContainsKey(owner))
                observations.Remove(observations.MinBy(item => item.Value.Status.CheckedAt).Key);
            observations[owner] = new(revision, new(state, clock.GetUtcNow(), detail, retryAt));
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
    private sealed record Observed(Guid Revision, WebSearchAvailability Status);
    // Monotonic timestamps (clock.GetTimestamp); long.MaxValue is an indefinite block.
    private sealed class Rate
    {
        internal long Next = long.MinValue;
        internal long? BlockedUntil;
        internal long LastUsed;
        internal double IntervalSeconds = 1;
    }
}
