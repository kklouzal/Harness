using System.Net;
using System.Text.Json;

internal enum TensorFoldStatsAvailability
{
    Available,
    // No stats route (servers before stats v1 answer 404), one Harness may not
    // read, or a schema version Harness does not interpret.
    Unsupported,
    Unavailable,
    Invalid
}

// One advisory snapshot of TensorFold's GET /v1/stats (schema v1). Readings are
// independent server-side values, not one atomic snapshot, and TensorFold's own
// admission stays authoritative. This is volatile presentation/admission-hint
// state: it is never persisted or added to the agent's runtime status block.
// A value the server omits or reports as null stays unknown, never zero.
internal sealed record TensorFoldServerStats(
    string? ServerVersion = null,
    string? Backend = null,
    string? InstanceId = null,
    DateTimeOffset? StartedAt = null,
    int? Lanes = null,
    int? PrefixCacheCapacity = null,
    long? RequestsInFlight = null,
    long? RequestsRunning = null,
    long? RequestsWaiting = null,
    bool? HeldForMemory = null,
    double? KvUsageRatio = null,
    long? KvFreeTokensEstimate = null,
    long? PrefixCacheEntries = null,
    long? PrefixCacheTokens = null)
{
    // Background admission rule: any admitted, running or queued request or a
    // memory hold is load (so a full set of lanes is too, since Lanes >= 1). The
    // schema has no foreground/background split, so every request counts,
    // including other clients' and Harness's own. Null means idle or unknown load.
    internal string? BusyReason()
    {
        if (HeldForMemory != true && RequestsWaiting is not > 0 && RequestsRunning is not > 0
            && RequestsInFlight is not > 0)
            return null;
        var parts = new List<string>(4);
        if (RequestsInFlight is long inFlight) parts.Add($"{inFlight} in flight");
        if (RequestsRunning is long running) parts.Add(Lanes is int total ? $"{running}/{total} lanes running" : $"{running} running");
        if (RequestsWaiting is long waiting) parts.Add($"{waiting} waiting");
        if (HeldForMemory == true) parts.Add("held for memory");
        return string.Join(", ", parts);
    }
}

// ObservedAt is wall-clock time for display; the reader times a reading's reuse
// on the monotonic clock, so a wall-clock step cannot stretch or cut it short.
internal sealed record TensorFoldStatsReading(
    TensorFoldStatsAvailability Availability,
    DateTimeOffset ObservedAt,
    TensorFoldServerStats? Stats = null);

// GET /api/provider/status `providerRuntime`: the default chat provider's live
// server view. Only `status` is set unless it is "available".
internal sealed record ProviderRuntimeStatusResponse(
    string Status,
    DateTimeOffset ObservedAt,
    string? ServerVersion = null,
    string? Backend = null,
    string? InstanceId = null,
    DateTimeOffset? StartedAt = null,
    int? Lanes = null,
    long? RequestsInFlight = null,
    long? RequestsRunning = null,
    long? RequestsWaiting = null,
    bool? HeldForMemory = null,
    double? KvUsageRatio = null,
    long? KvFreeTokensEstimate = null,
    long? PrefixCacheEntries = null,
    int? PrefixCacheCapacity = null,
    long? PrefixCacheTokens = null,
    // The background-admission rule's current verdict: null admits.
    string? BackgroundDeferral = null)
{
    internal static ProviderRuntimeStatusResponse From(TensorFoldStatsReading reading)
    {
        var status = reading.Availability.ToString().ToLowerInvariant();
        if (reading.Stats is not { } stats) return new(status, reading.ObservedAt);
        return new(status, reading.ObservedAt, stats.ServerVersion, stats.Backend, stats.InstanceId,
            stats.StartedAt, stats.Lanes, stats.RequestsInFlight, stats.RequestsRunning, stats.RequestsWaiting,
            stats.HeldForMemory, stats.KvUsageRatio, stats.KvFreeTokensEstimate, stats.PrefixCacheEntries,
            stats.PrefixCacheCapacity, stats.PrefixCacheTokens, stats.BusyReason());
    }
}

// Pull-only reader: no timer polls the server. Concurrent callers for one server
// share a single bounded request, and results are reused for a short lifetime
// that depends on what was learned (a missing route is rechecked rarely, since
// each probe of it adds a line to TensorFold's request log).
internal sealed class TensorFoldServerStatsReader(
    IHttpClientFactory httpClientFactory,
    ILogger<TensorFoldServerStatsReader> logger,
    TimeProvider? timeProvider = null)
{
    internal const int SupportedSchemaVersion = 1;
    // Schema v1 is about 1-2 KiB; this allows a per-lane array and growth.
    internal const int MaxResponseBytes = 65_536;
    internal const int MaximumEndpoints = 64;
    internal static readonly TimeSpan FetchTimeout = TimeSpan.FromSeconds(2);
    // Background dispatch rechecks are >= 30 s apart; 2 s keeps one reading
    // shared by concurrent asks without acting on a long-stale load.
    internal static readonly TimeSpan AvailableLifetime = TimeSpan.FromSeconds(2);
    internal static readonly TimeSpan UnsupportedLifetime = TimeSpan.FromMinutes(5);
    internal static readonly TimeSpan FailureLifetime = TimeSpan.FromSeconds(30);

    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;
    private readonly object gate = new();
    private readonly Dictionary<string, Entry> entries = new(StringComparer.Ordinal);
    private readonly LinkedList<string> order = [];

    internal static TimeSpan LifetimeOf(TensorFoldStatsAvailability availability) => availability switch
    {
        TensorFoldStatsAvailability.Available => AvailableLifetime,
        TensorFoldStatsAvailability.Unsupported => UnsupportedLifetime,
        TensorFoldStatsAvailability.Unavailable or TensorFoldStatsAvailability.Invalid => FailureLifetime,
        _ => throw new ArgumentOutOfRangeException(nameof(availability))
    };

    internal async Task<TensorFoldStatsReading> ReadAsync(ProviderConfig provider, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(provider);
        if (provider.Type != ProviderTypes.TensorFold)
            throw new ArgumentException("Server statistics are read only from TensorFold providers.", nameof(provider));
        cancellationToken.ThrowIfCancellationRequested();
        var root = TensorFoldEndpoint.Root(provider);
        // One reading per server, shared by its providers; it is fetched with the first asker's credential.
        var key = root.AbsoluteUri;
        Task<Fetched> fetch;
        lock (gate)
        {
            if (entries.TryGetValue(key, out var existing)
                && (!existing.Fetch.IsCompleted || existing.Fetch.IsCompletedSuccessfully
                    && clock.GetElapsedTime(existing.Fetch.Result.Timestamp)
                        < LifetimeOf(existing.Fetch.Result.Reading.Availability)))
            {
                order.Remove(existing.OrderNode);
                order.AddLast(existing.OrderNode);
                fetch = existing.Fetch;
            }
            else
            {
                if (existing is null && entries.Count >= MaximumEndpoints)
                {
                    // Pending shared requests own their slot through completion,
                    // even after every caller stops observing. Evict only a
                    // completed reading; saturation is unknown advisory state.
                    var victim = order.First;
                    while (victim is not null && !entries[victim.Value].Fetch.IsCompleted)
                        victim = victim.Next;
                    if (victim is null)
                        return new(TensorFoldStatsAvailability.Unavailable, clock.GetUtcNow());
                    order.Remove(victim);
                    entries.Remove(victim.Value);
                }
                if (existing is not null) order.Remove(existing.OrderNode);
                var previous = existing?.Fetch is { IsCompletedSuccessfully: true } completed
                    ? completed.Result.Reading.Availability : (TensorFoldStatsAvailability?)null;
                // Shared by every waiter: a cancelled caller must not cancel it.
                fetch = FetchAsync(provider.Id, root, previous);
                entries[key] = new(fetch, order.AddLast(key));
            }
        }
        return (await fetch.WaitAsync(cancellationToken)).Reading;
    }

    private async Task<Fetched> FetchAsync(Guid providerId, Uri root, TensorFoldStatsAvailability? previous)
    {
        // Started under the reader's lock: leave it before any request work runs.
        await Task.Yield();
        var (availability, stats, diagnostic) = await RequestAsync(providerId, root);
        var reading = new TensorFoldStatsReading(availability, clock.GetUtcNow(), stats);
        var timestamp = clock.GetTimestamp();
        // Log transitions only: a steady missing route or outage is not repeated
        // every lifetime. Only project-owned diagnostics, never response bodies.
        if (availability != previous)
        {
            var server = root.GetLeftPart(UriPartial.Authority);
            if (availability == TensorFoldStatsAvailability.Invalid)
            {
                if (logger.IsEnabled(LogLevel.Warning))
                    logger.LogWarning("TensorFold statistics from {Server} were rejected ({Diagnostic}); background work is not load-gated until a valid reading",
                        server, diagnostic);
            }
            else if (logger.IsEnabled(LogLevel.Information))
                logger.LogInformation("TensorFold statistics from {Server} are {Availability}{Diagnostic}",
                    server, availability.ToString().ToLowerInvariant(),
                    diagnostic is null ? "" : $" ({diagnostic}); background work is not load-gated");
        }
        return new(reading, timestamp);
    }

    private async Task<(TensorFoldStatsAvailability, TensorFoldServerStats?, string?)> RequestAsync(Guid providerId, Uri root)
    {
        using var timeout = new CancellationTokenSource(FetchTimeout, clock);
        try
        {
            using var request = ProviderHttp.Request(providerId, HttpMethod.Get, new Uri(root, "v1/stats"));
            using var client = httpClientFactory.CreateClient(OpenAiCompatibleContextService.HttpClientName);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed
                or HttpStatusCode.NotImplemented or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                return (TensorFoldStatsAvailability.Unsupported, null, $"HTTP {(int)response.StatusCode}");
            if (!response.IsSuccessStatusCode)
                return (TensorFoldStatsAvailability.Unavailable, null, $"HTTP {(int)response.StatusCode}");
            if (!string.Equals(response.Content.Headers.ContentType?.MediaType, "application/json",
                    StringComparison.OrdinalIgnoreCase))
                return (TensorFoldStatsAvailability.Invalid, null, "not JSON");
            if (response.Content.Headers.ContentLength > MaxResponseBytes)
                return (TensorFoldStatsAvailability.Invalid, null, $"larger than {MaxResponseBytes} bytes");
            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
            await using var bounded = new BoundedReadStream(stream, MaxResponseBytes,
                () => new StatsFormatException($"larger than {MaxResponseBytes} bytes"));
            using var document = await JsonDocument.ParseAsync(bounded, new JsonDocumentOptions
            {
                AllowTrailingCommas = false,
                AllowDuplicateProperties = false,
                CommentHandling = JsonCommentHandling.Disallow,
                MaxDepth = 16
            }, timeout.Token);
            return Parse(document.RootElement);
        }
        catch (StatsFormatException exception) // the bounded stream's size limit
        {
            return (TensorFoldStatsAvailability.Invalid, null, exception.Message);
        }
        catch (JsonException)
        {
            return (TensorFoldStatsAvailability.Invalid, null, "malformed JSON");
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException
            or OperationCanceledException or TimeoutException)
        {
            return (TensorFoldStatsAvailability.Unavailable, null,
                exception is OperationCanceledException
                    ? $"no response within {FetchTimeout.TotalSeconds:0} s" : "unreachable");
        }
    }

    // Unknown fields are ignored; a known field with the wrong type or range
    // rejects the whole reading rather than guessing at its meaning.
    internal static (TensorFoldStatsAvailability Availability, TensorFoldServerStats? Stats, string? Diagnostic) Parse(
        JsonElement root)
    {
        try { return ParseCore(root); }
        catch (StatsFormatException exception)
        {
            return (TensorFoldStatsAvailability.Invalid, null, exception.Message);
        }
    }

    private static (TensorFoldStatsAvailability, TensorFoldServerStats?, string?) ParseCore(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) throw new StatsFormatException("not a JSON object");
        if (Optional(root, "object") is { } kind)
        {
            string? name = null;
            try { if (kind.ValueKind == JsonValueKind.String) name = kind.GetString(); }
            catch (InvalidOperationException) { } // malformed escaped text is an invalid reading
            if (name is not ("providerone.stats" or "tensorfold.stats")) throw new StatsFormatException("unexpected object type");
        }
        if (Optional(root, "schema_version") is not { ValueKind: JsonValueKind.Number } version
            || !version.TryGetInt32(out var schema))
            throw new StatsFormatException("missing schema_version");
        // A different schema version may change meanings: read none of it.
        if (schema != SupportedSchemaVersion)
            return (TensorFoldStatsAvailability.Unsupported, null, $"schema_version {schema}");
        var server = Section(root, "server");
        var limits = Section(root, "limits");
        var load = Section(root, "load");
        var kv = Section(root, "kv");
        var prefix = Section(root, "prefix_cache");
        var stats = new TensorFoldServerStats(
            ServerVersion: Text(server, "version", 64),
            Backend: Text(server, "backend", 32),
            InstanceId: Text(server, "instance_id", 128),
            StartedAt: UnixTime(server, "started_unix_s"),
            Lanes: (int?)Count(limits, "lanes", minimum: 1, maximum: int.MaxValue),
            PrefixCacheCapacity: (int?)Count(limits, "prefix_cache_entries", maximum: int.MaxValue),
            RequestsInFlight: Count(load, "requests_in_flight"),
            RequestsRunning: Count(load, "requests_running"),
            RequestsWaiting: Count(load, "requests_waiting"),
            HeldForMemory: Flag(load, "held_for_memory"),
            KvUsageRatio: Ratio(kv, "usage_ratio"),
            KvFreeTokensEstimate: Count(kv, "free_tokens_estimate"),
            PrefixCacheEntries: Count(prefix, "entries"),
            PrefixCacheTokens: Count(prefix, "tokens"));
        return (TensorFoldStatsAvailability.Available, stats, null);
    }

    private static JsonElement? Optional(JsonElement parent, string name) =>
        parent.TryGetProperty(name, out var value) && value.ValueKind != JsonValueKind.Null ? value : null;

    private static JsonElement? Section(JsonElement root, string name) => Optional(root, name) switch
    {
        null => null,
        { ValueKind: JsonValueKind.Object } value => value,
        _ => throw new StatsFormatException($"{name} is not an object")
    };

    private static string? Text(JsonElement? section, string name, int maximum)
    {
        if (section is not { } parent || Optional(parent, name) is not { } value) return null;
        string? text = null;
        try { if (value.ValueKind == JsonValueKind.String) text = value.GetString(); }
        catch (InvalidOperationException) { } // an escaped lone surrogate: rejected below
        if (!ProviderResultContract.ValidText(text, maximum))
            throw new StatsFormatException($"invalid {name}");
        return text;
    }

    private static long? Count(JsonElement? section, string name, long minimum = 0,
        long maximum = ProviderTelemetryContract.MaxJsonSafeInteger)
    {
        if (section is not { } parent || Optional(parent, name) is not { } value) return null;
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt64(out var count)
            || count < minimum || count > maximum)
            throw new StatsFormatException($"invalid {name}");
        return count;
    }

    private static bool? Flag(JsonElement? section, string name)
    {
        if (section is not { } parent || Optional(parent, name) is not { } value) return null;
        return value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => throw new StatsFormatException($"invalid {name}")
        };
    }

    private static double? Ratio(JsonElement? section, string name)
    {
        if (section is not { } parent || Optional(parent, name) is not { } value) return null;
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetDouble(out var ratio)
            || !double.IsFinite(ratio) || ratio < 0)
            throw new StatsFormatException($"invalid {name}");
        return ratio;
    }

    private static DateTimeOffset? UnixTime(JsonElement? section, string name)
    {
        if (section is not { } parent || Optional(parent, name) is not { } value) return null;
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetDouble(out var seconds)
            || !double.IsFinite(seconds) || seconds < 0 || seconds > 253_402_300_799)
            throw new StatsFormatException($"invalid {name}");
        return DateTimeOffset.FromUnixTimeMilliseconds((long)Math.Floor(seconds * 1000));
    }

    // Timestamp: the monotonic clock (TimeProvider.GetTimestamp) when the reading was taken.
    private sealed record Fetched(TensorFoldStatsReading Reading, long Timestamp);

    private sealed record Entry(Task<Fetched> Fetch, LinkedListNode<string> OrderNode);

    // Project-owned diagnostic text only; never the response body.
    private sealed class StatsFormatException(string message) : Exception(message);
}
