using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Harness.Server.Tests;

public sealed class TensorFoldServerStatsTests
{
    // r2 E1 example (schema v1), including sections Harness does not read.
    internal const string StatsV1 = """
        {"object":"tensorfold.stats","schema_version":1,
         "time":{"unix_s":1791000000.123,"uptime_s":4521.7},
         "server":{"version":"0.6.7","backend":"cuda","instance_id":"3f9c2a","started_unix_s":1790995478.4},
         "model":{"id":"Qwen3.8-Flash-Next","aliases":[],"context_length":1048576,"vision":true},
         "limits":{"lanes":4,"pending_requests":null,"http_connections":null,"prefix_cache_entries":8},
         "load":{"requests_in_flight":1,"requests_running":1,"requests_waiting":0,
                 "lanes":{"decode":1,"prefill":0,"memory_wait":0},"held_for_memory":false,"http_connections_in_use":2},
         "kv":{"budget_bytes":1000,"held_bytes":250,"usage_ratio":0.25,"bytes_per_token":2,
               "free_tokens_estimate":375,"stream_tokens":[12345]},
         "prefix_cache":{"entries":5,"tokens":412000},
         "totals":{"requests":4,"finished":{"stop":3},"generated_tokens":111},
         "future_field":{"nested":[1,2,3]}}
        """;

    [Theory]
    [InlineData("tensorfold.stats")]
    [InlineData("providerone.stats")]
    public void SchemaV1SnapshotIsReadAndUnknownFieldsAreIgnored(string schema)
    {
        using var document = JsonDocument.Parse(StatsV1.Replace("tensorfold.stats", schema, StringComparison.Ordinal));
        var (availability, stats, diagnostic) = TensorFoldServerStatsReader.Parse(document.RootElement);

        Assert.Equal(TensorFoldStatsAvailability.Available, availability);
        Assert.Null(diagnostic);
        Assert.Equal(new TensorFoldServerStats(
            ServerVersion: "0.6.7", Backend: "cuda", InstanceId: "3f9c2a",
            StartedAt: DateTimeOffset.FromUnixTimeMilliseconds(1_790_995_478_400),
            Lanes: 4, PrefixCacheCapacity: 8, RequestsInFlight: 1, RequestsRunning: 1, RequestsWaiting: 0,
            HeldForMemory: false, KvUsageRatio: 0.25, KvFreeTokensEstimate: 375,
            PrefixCacheEntries: 5, PrefixCacheTokens: 412_000), stats);
    }

    [Fact]
    public void AbsentAndNullValuesStayUnknown()
    {
        using var document = JsonDocument.Parse(
            """{"schema_version":1,"server":null,"load":{"requests_running":null},"kv":null}""");
        var (availability, stats, _) = TensorFoldServerStatsReader.Parse(document.RootElement);

        Assert.Equal(TensorFoldStatsAvailability.Available, availability);
        Assert.Equal(new TensorFoldServerStats(), stats);
        Assert.Null(stats!.BusyReason());
    }

    [Theory]
    [InlineData("""{"schema_version":1,"limits":{"lanes":"4"}}""", "invalid lanes")]
    [InlineData("""{"schema_version":1,"limits":{"lanes":0}}""", "invalid lanes")]
    [InlineData("""{"schema_version":1,"load":{"requests_running":-1}}""", "invalid requests_running")]
    [InlineData("""{"schema_version":1,"load":{"requests_waiting":1.5}}""", "invalid requests_waiting")]
    [InlineData("""{"schema_version":1,"load":{"requests_in_flight":9007199254740992}}""", "invalid requests_in_flight")]
    [InlineData("""{"schema_version":1,"load":{"held_for_memory":1}}""", "invalid held_for_memory")]
    [InlineData("""{"schema_version":1,"load":[]}""", "load is not an object")]
    [InlineData("""{"schema_version":1,"kv":{"usage_ratio":-0.1}}""", "invalid usage_ratio")]
    [InlineData("""{"schema_version":1,"server":{"version":5}}""", "invalid version")]
    [InlineData("""{"schema_version":1,"server":{"instance_id":" padded "}}""", "invalid instance_id")]
    [InlineData("""{"schema_version":1,"server":{"started_unix_s":-1}}""", "invalid started_unix_s")]
    [InlineData("""{"schema_version":"1"}""", "missing schema_version")]
    [InlineData("""{"load":{}}""", "missing schema_version")]
    [InlineData("""{"object":"list","schema_version":1}""", "unexpected object type")]
    [InlineData("""{"object":"\uD800","schema_version":1}""", "unexpected object type")]
    [InlineData("""{"object":"\uDC00","schema_version":1}""", "unexpected object type")]
    [InlineData("""{"object":[],"schema_version":1}""", "unexpected object type")]
    [InlineData("""[]""", "not a JSON object")]
    public void WrongTypesAndRangesRejectTheWholeReading(string json, string diagnostic)
    {
        using var document = JsonDocument.Parse(json);
        var (availability, stats, reported) = TensorFoldServerStatsReader.Parse(document.RootElement);
        Assert.Equal(TensorFoldStatsAvailability.Invalid, availability);
        Assert.Null(stats);
        Assert.Equal(diagnostic, reported);
    }

    [Fact]
    public void AnotherSchemaVersionIsNotInterpreted()
    {
        using var document = JsonDocument.Parse("""{"schema_version":2,"load":{"requests_running":"many"}}""");
        var (availability, stats, diagnostic) = TensorFoldServerStatsReader.Parse(document.RootElement);
        Assert.Equal(TensorFoldStatsAvailability.Unsupported, availability);
        Assert.Null(stats);
        Assert.Equal("schema_version 2", diagnostic);
    }

    [Theory]
    [InlineData(0L, 0L, 0L, false, 4, null)]
    [InlineData(null, 0L, 0L, false, null, null)]
    [InlineData(1L, 0L, 1L, false, 4, "1 in flight, 0/4 lanes running, 1 waiting")]
    [InlineData(1L, 1L, 0L, false, 4, "1 in flight, 1/4 lanes running, 0 waiting")]
    [InlineData(null, 2L, null, null, null, "2 running")]
    [InlineData(0L, 0L, 0L, true, 4, "0 in flight, 0/4 lanes running, 0 waiting, held for memory")]
    [InlineData(null, null, null, true, null, "held for memory")]
    public void BusyReasonTreatsAnyRequestOrMemoryHoldAsLoad(
        long? inFlight, long? running, long? waiting, bool? held, int? lanes, string? expected)
    {
        var stats = new TensorFoldServerStats(Lanes: lanes, RequestsInFlight: inFlight,
            RequestsRunning: running, RequestsWaiting: waiting, HeldForMemory: held);
        Assert.Equal(expected, stats.BusyReason());
    }

    [Theory]
    [InlineData("http://provider.invalid/prefix/")]
    [InlineData("http://provider.invalid/prefix/v1/")]
    [InlineData("http://provider.invalid/prefix/v1")]
    public async Task ReadsTheServerRootStatsRouteAndReusesAFreshReading(string endpoint)
    {
        var clock = new ManualClock();
        var handler = new Handler(_ => Json(StatsV1));
        var reader = new TensorFoldServerStatsReader(handler, NullLogger<TensorFoldServerStatsReader>.Instance, clock);
        var provider = TensorFoldContextServiceTests.Provider(endpoint);

        var first = await reader.ReadAsync(provider, TestContext.Current.CancellationToken);
        var second = await reader.ReadAsync(provider with { Id = Guid.NewGuid() }, TestContext.Current.CancellationToken);

        Assert.Same(first, second);
        Assert.Equal(TensorFoldStatsAvailability.Available, first.Availability);
        Assert.Equal(clock.Now, first.ObservedAt);
        Assert.Equal(["/prefix/v1/stats"], handler.Paths);
        Assert.Equal(HttpMethod.Get, Assert.Single(handler.Methods));

        clock.Advance(TensorFoldServerStatsReader.AvailableLifetime);
        var third = await reader.ReadAsync(provider, TestContext.Current.CancellationToken);
        Assert.NotSame(first, third);
        Assert.Equal(2, handler.Paths.Count);
    }

    // N1: reuse is a monotonic duration. A backward wall-clock step must not keep
    // a load reading "fresh" for the size of the step, nor a forward one expire it.
    [Fact]
    public async Task AWallClockStepDoesNotChangeHowLongAReadingIsReused()
    {
        var clock = new ManualClock();
        var handler = new Handler(_ => Json(StatsV1));
        var reader = new TensorFoldServerStatsReader(handler, NullLogger<TensorFoldServerStatsReader>.Instance, clock);
        var provider = TensorFoldContextServiceTests.Provider();
        var token = TestContext.Current.CancellationToken;

        var first = await reader.ReadAsync(provider, token);
        clock.StepWallClock(TimeSpan.FromHours(1));
        Assert.Same(first, await reader.ReadAsync(provider, token));
        clock.StepWallClock(TimeSpan.FromHours(-2));
        clock.Advance(TensorFoldServerStatsReader.AvailableLifetime);
        var second = await reader.ReadAsync(provider, token);

        Assert.NotSame(first, second);
        Assert.Equal(2, handler.Paths.Count);
        // The displayed observation time is still the wall clock at the reading.
        Assert.Equal(clock.Now, second.ObservedAt);
    }

    // M6: at most MaximumEndpoints servers are remembered; the least recently
    // used one is forgotten first and is simply read again when next asked.
    [Fact]
    public async Task TheEndpointTableKeepsTheMostRecentlyUsedServers()
    {
        var handler = new Handler(_ => Json(StatsV1));
        var reader = new TensorFoldServerStatsReader(handler, NullLogger<TensorFoldServerStatsReader>.Instance,
            new ManualClock());
        var token = TestContext.Current.CancellationToken;
        ProviderConfig Server(int index) => TensorFoldContextServiceTests.Provider($"http://provider.invalid/s{index}/v1/");

        for (var index = 0; index < TensorFoldServerStatsReader.MaximumEndpoints; index++)
            await reader.ReadAsync(Server(index), token);
        await reader.ReadAsync(Server(0), token);
        await reader.ReadAsync(Server(TensorFoldServerStatsReader.MaximumEndpoints), token);
        Assert.Equal(TensorFoldServerStatsReader.MaximumEndpoints + 1, handler.Paths.Count);

        await reader.ReadAsync(Server(0), token);
        await reader.ReadAsync(Server(TensorFoldServerStatsReader.MaximumEndpoints), token);
        Assert.Equal(TensorFoldServerStatsReader.MaximumEndpoints + 1, handler.Paths.Count);
        await reader.ReadAsync(Server(1), token);
        Assert.Equal(TensorFoldServerStatsReader.MaximumEndpoints + 2, handler.Paths.Count);
        Assert.Equal(2, handler.Paths.Count(path => path == "/s1/v1/stats"));
    }

    // Production TensorFold before stats v1 answers 404: no stats, rechecked rarely.
    [Theory]
    [InlineData(HttpStatusCode.NotFound, nameof(TensorFoldStatsAvailability.Unsupported))]
    [InlineData(HttpStatusCode.Unauthorized, nameof(TensorFoldStatsAvailability.Unsupported))]
    [InlineData(HttpStatusCode.Forbidden, nameof(TensorFoldStatsAvailability.Unsupported))]
    [InlineData(HttpStatusCode.MethodNotAllowed, nameof(TensorFoldStatsAvailability.Unsupported))]
    [InlineData(HttpStatusCode.NotImplemented, nameof(TensorFoldStatsAvailability.Unsupported))]
    [InlineData(HttpStatusCode.InternalServerError, nameof(TensorFoldStatsAvailability.Unavailable))]
    [InlineData(HttpStatusCode.ServiceUnavailable, nameof(TensorFoldStatsAvailability.Unavailable))]
    public async Task HttpFailuresAreClassifiedAndCachedForTheirLifetime(HttpStatusCode status, string expectedName)
    {
        var expected = Enum.Parse<TensorFoldStatsAvailability>(expectedName);
        var clock = new ManualClock();
        var handler = new Handler(_ => new HttpResponseMessage(status)
        {
            Content = new StringContent("{\"error\":\"not found\"}", Encoding.UTF8, "application/json")
        });
        var logger = new RecordingLogger<TensorFoldServerStatsReader>();
        var reader = new TensorFoldServerStatsReader(handler, logger, clock);
        var provider = TensorFoldContextServiceTests.Provider();

        var reading = await reader.ReadAsync(provider, TestContext.Current.CancellationToken);
        Assert.Equal(expected, reading.Availability);
        Assert.Null(reading.Stats);

        clock.Advance(TensorFoldServerStatsReader.LifetimeOf(expected) - TimeSpan.FromMilliseconds(1));
        await reader.ReadAsync(provider, TestContext.Current.CancellationToken);
        Assert.Single(handler.Paths);
        clock.Advance(TimeSpan.FromMilliseconds(1));
        await reader.ReadAsync(provider, TestContext.Current.CancellationToken);
        Assert.Equal(2, handler.Paths.Count);
        // One transition, not one line per recheck; no response body in the log.
        var entry = Assert.Single(logger.Entries);
        Assert.Contains($"HTTP {(int)status}", entry.Message, StringComparison.Ordinal);
        Assert.Contains("http://provider.invalid", entry.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("not found", entry.Message, StringComparison.Ordinal);
        Assert.Equal(LogLevel.Information, entry.Level);
    }

    [Fact]
    public async Task UnusableResponsesAreInvalidOrUnavailableWithoutThrowing()
    {
        var responses = new Queue<Func<HttpResponseMessage>>([
            () => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(StatsV1, Encoding.UTF8, "text/plain") },
            () => Json("{\"schema_version\":1,\"schema_version\":1}"),
            () => Json("{\"schema_version\":1,\"pad\":\"" + new string('x', TensorFoldServerStatsReader.MaxResponseBytes) + "\"}"),
            () => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new UnsizedContent(Encoding.UTF8.GetBytes(
                    "{\"schema_version\":1,\"pad\":\"" + new string('x', TensorFoldServerStatsReader.MaxResponseBytes) + "\"}"))
            },
            () => throw new HttpRequestException("connection refused")
        ]);
        var clock = new ManualClock();
        var logger = new RecordingLogger<TensorFoldServerStatsReader>();
        var reader = new TensorFoldServerStatsReader(new Handler(_ => responses.Dequeue()()), logger, clock);
        var provider = TensorFoldContextServiceTests.Provider();
        var observed = new List<TensorFoldStatsAvailability>();
        for (var index = 0; index < 5; index++)
        {
            observed.Add((await reader.ReadAsync(provider, TestContext.Current.CancellationToken)).Availability);
            clock.Advance(TensorFoldServerStatsReader.FailureLifetime);
        }

        Assert.Equal([TensorFoldStatsAvailability.Invalid, TensorFoldStatsAvailability.Invalid,
            TensorFoldStatsAvailability.Invalid, TensorFoldStatsAvailability.Invalid,
            TensorFoldStatsAvailability.Unavailable], observed);
        Assert.Equal([LogLevel.Warning, LogLevel.Information], logger.Entries.Select(entry => entry.Level));
        Assert.Contains("not JSON", logger.Entries[0].Message, StringComparison.Ordinal);
        Assert.Contains("unreachable", logger.Entries[1].Message, StringComparison.Ordinal);
        Assert.DoesNotContain("connection refused", logger.Entries[1].Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MalformedObjectTextIsAnInvalidCachedReadingWithoutAProviderException()
    {
        var clock = new ManualClock();
        var logger = new RecordingLogger<TensorFoldServerStatsReader>();
        var handler = new Handler(_ => Json("""{"object":"\uD800","schema_version":1}"""));
        var reader = new TensorFoldServerStatsReader(handler, logger, clock);
        var provider = TensorFoldContextServiceTests.Provider();

        var first = await reader.ReadAsync(provider, TestContext.Current.CancellationToken);
        var second = await reader.ReadAsync(provider, TestContext.Current.CancellationToken);

        Assert.Equal(TensorFoldStatsAvailability.Invalid, first.Availability);
        Assert.Null(first.Stats);
        Assert.Same(first, second);
        Assert.Single(handler.Paths);
        Assert.Contains("unexpected object type", Assert.Single(logger.Entries).Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ConcurrentReadersShareOneRequestAndACancelledWaiterDoesNotCancelIt()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new Handler(async (_, _) =>
        {
            started.TrySetResult();
            await release.Task;
            return Json(StatsV1);
        });
        var reader = new TensorFoldServerStatsReader(handler, NullLogger<TensorFoldServerStatsReader>.Instance, new ManualClock());
        var provider = TensorFoldContextServiceTests.Provider();
        using var cancelled = new CancellationTokenSource();

        var abandoned = reader.ReadAsync(provider, cancelled.Token);
        var waiting = reader.ReadAsync(provider, TestContext.Current.CancellationToken);
        await started.Task.WaitAsync(TestContext.Current.CancellationToken);
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => abandoned);
        release.SetResult();

        Assert.Equal(TensorFoldStatsAvailability.Available, (await waiting).Availability);
        Assert.Single(handler.Paths);
    }

    [Fact]
    public async Task PendingFetchesKeepTheirSlotsAndSaturationStaysUnknownUntilARealCompletion()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        var token = deadline.Token;
        var gates = Enumerable.Range(0, TensorFoldServerStatsReader.MaximumEndpoints + 1)
            .Select(_ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).ToArray();
        var started = new SemaphoreSlim(0);
        var handler = new Handler(async (request, requestToken) =>
        {
            var id = int.Parse(request.RequestUri!.Segments[1].TrimEnd('/'), CultureInfo.InvariantCulture);
            started.Release();
            await gates[id].Task.WaitAsync(requestToken);
            return Json(StatsV1);
        });
        var reader = new TensorFoldServerStatsReader(handler, NullLogger<TensorFoldServerStatsReader>.Instance,
            new PausedFetchClock());
        ProviderConfig Server(int id) => TensorFoldContextServiceTests.Provider($"http://provider.invalid/{id}/");
        var pending = new List<Task<TensorFoldStatsReading>>();
        Exception? primary = null;
        try
        {
            for (var i = 0; i < TensorFoldServerStatsReader.MaximumEndpoints; i++)
            {
                pending.Add(reader.ReadAsync(Server(i), CancellationToken.None));
                await started.WaitAsync(token);
            }
            var saturation = reader.ReadAsync(Server(TensorFoldServerStatsReader.MaximumEndpoints), CancellationToken.None);
            pending.Add(saturation);
            var saturated = await saturation.WaitAsync(token);
            Assert.Equal(TensorFoldStatsAvailability.Unavailable, saturated.Availability);
            Assert.Null(saturated.Stats);
            Assert.Equal(TensorFoldServerStatsReader.MaximumEndpoints, handler.Paths.Count);

            using var cancelled = new CancellationTokenSource();
            var abandoned = reader.ReadAsync(Server(0), cancelled.Token);
            cancelled.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => abandoned);
            Assert.Equal(TensorFoldServerStatsReader.MaximumEndpoints, handler.Paths.Count);
            Assert.False(pending[0].IsCompleted);

            gates[1].TrySetResult();
            Assert.Equal(TensorFoldStatsAvailability.Available, (await pending[1].WaitAsync(token)).Availability);
            var admitted = reader.ReadAsync(Server(TensorFoldServerStatsReader.MaximumEndpoints), CancellationToken.None);
            pending.Add(admitted);
            await started.WaitAsync(token);
            Assert.Equal(TensorFoldServerStatsReader.MaximumEndpoints + 1, handler.Paths.Count);
            gates[0].TrySetResult();
            Assert.Equal(TensorFoldStatsAvailability.Available, (await pending[0].WaitAsync(token)).Availability);
            Assert.Equal(TensorFoldServerStatsReader.MaximumEndpoints + 1, handler.Paths.Count);
            gates[^1].TrySetResult();
            Assert.Equal(TensorFoldStatsAvailability.Available, (await admitted.WaitAsync(token)).Availability);
        }
        catch (Exception failure) { primary = failure; throw; }
        finally
        {
            foreach (var gate in gates) gate.TrySetResult();
            try { await Task.WhenAll(pending); }
            catch (Exception cleanup) when (primary is not null) { throw new AggregateException(primary, cleanup); }
            finally { started.Dispose(); }
        }
    }

    [Fact]
    public async Task AlreadyCancelledReaderDoesNotStartUnobservedSharedWork()
    {
        var handler = new Handler(_ => Json(StatsV1));
        var reader = new TensorFoldServerStatsReader(handler, NullLogger<TensorFoldServerStatsReader>.Instance);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            reader.ReadAsync(TensorFoldContextServiceTests.Provider(), cancelled.Token));
        Assert.Empty(handler.Paths);
    }

    // This ownership oracle does not advance logical time. Deadline firing has
    // independent real-timer coverage in ASilentServerIsUnavailableAfterTheFetchDeadline.
    private sealed class PausedFetchClock : TimeProvider
    {
        public override long GetTimestamp() => 0;
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new PausedTimer();
            timer.Change(dueTime, period);
            return timer;
        }

        private sealed class PausedTimer : ITimer
        {
            private int disposed;
            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                Assert.Equal(Timeout.InfiniteTimeSpan, period);
                Assert.True(dueTime == TensorFoldServerStatsReader.FetchTimeout || dueTime == Timeout.InfiniteTimeSpan);
                return Volatile.Read(ref disposed) == 0;
            }
            public void Dispose() => Interlocked.Exchange(ref disposed, 1);
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }
    }

    [Fact]
    public async Task ASilentServerIsUnavailableAfterTheFetchDeadline()
    {
        var handler = new Handler(async (_, token) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return Json(StatsV1);
        });
        var reader = new TensorFoldServerStatsReader(handler, NullLogger<TensorFoldServerStatsReader>.Instance);
        var elapsed = System.Diagnostics.Stopwatch.StartNew();

        var reading = await reader.ReadAsync(TensorFoldContextServiceTests.Provider(), TestContext.Current.CancellationToken);

        Assert.Equal(TensorFoldStatsAvailability.Unavailable, reading.Availability);
        Assert.InRange(elapsed.Elapsed, TensorFoldServerStatsReader.FetchTimeout - TimeSpan.FromMilliseconds(100),
            TensorFoldServerStatsReader.FetchTimeout + TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task OnlyTensorFoldProvidersAreRead()
    {
        var reader = new TensorFoldServerStatsReader(new Handler(_ => Json(StatsV1)),
            NullLogger<TensorFoldServerStatsReader>.Instance);
        await Assert.ThrowsAsync<ArgumentException>(() => reader.ReadAsync(
            TensorFoldContextServiceTests.Provider() with { Type = ProviderTypes.Vllm },
            TestContext.Current.CancellationToken));
    }

    [Fact]
    public void RuntimeStatusProjectsTheReadingAndTheAdmissionVerdict()
    {
        var at = DateTimeOffset.Parse("2026-10-15T12:00:00Z", CultureInfo.InvariantCulture);
        Assert.Equal(new ProviderRuntimeStatusResponse("unsupported", at),
            ProviderRuntimeStatusResponse.From(new(TensorFoldStatsAvailability.Unsupported, at)));
        var busy = ProviderRuntimeStatusResponse.From(new(TensorFoldStatsAvailability.Available, at,
            new TensorFoldServerStats(Lanes: 4, RequestsRunning: 4, RequestsWaiting: 0, KvUsageRatio: 0.5)));
        Assert.Equal("available", busy.Status);
        Assert.Equal("4/4 lanes running, 0 waiting", busy.BackgroundDeferral);
        Assert.Equal(0.5, busy.KvUsageRatio);
        Assert.Null(ProviderRuntimeStatusResponse.From(new(TensorFoldStatsAvailability.Available, at,
            new TensorFoldServerStats(RequestsRunning: 0, RequestsWaiting: 0))).BackgroundDeferral);
    }

    internal static HttpResponseMessage Json(string json) =>
        new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    // Wall-clock and monotonic time advance together unless a test steps the
    // wall clock alone (an NTP correction or a manual change).
    internal sealed class ManualClock : TimeProvider
    {
        private long elapsedTicks;
        internal DateTimeOffset Now { get; private set; } =
            DateTimeOffset.Parse("2026-10-15T12:00:00Z", CultureInfo.InvariantCulture);
        internal void Advance(TimeSpan duration)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(duration, TimeSpan.Zero);
            Now += duration;
            elapsedTicks += duration.Ticks;
        }
        internal void StepWallClock(TimeSpan step) => Now += step;
        public override DateTimeOffset GetUtcNow() => Now;
        public override long GetTimestamp() => elapsedTicks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    }

    internal sealed class Handler : IHttpClientFactory
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond;
        private readonly ConcurrentQueue<(HttpMethod Method, string Path)> requests = new();

        internal Handler(Func<HttpRequestMessage, HttpResponseMessage> respond)
            : this((request, _) => Task.FromResult(respond(request))) { }

        internal Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) =>
            this.respond = respond;

        internal IReadOnlyList<string> Paths => requests.Select(item => item.Path).ToArray();
        internal IReadOnlyList<HttpMethod> Methods => requests.Select(item => item.Method).ToArray();

        public HttpClient CreateClient(string name)
        {
            Assert.Equal(OpenAiCompatibleContextService.HttpClientName, name);
            return new(new MessageHandler(this)) { Timeout = Timeout.InfiniteTimeSpan };
        }

        private sealed class MessageHandler(Handler owner) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                owner.requests.Enqueue((request.Method, request.RequestUri!.AbsolutePath));
                return owner.respond(request, cancellationToken);
            }
        }
    }

    // Chunked-style body with no Content-Length: only the bounded read limits it.
    private sealed class UnsizedContent : HttpContent
    {
        private readonly byte[] bytes;
        internal UnsizedContent(byte[] bytes)
        {
            this.bytes = bytes;
            Headers.ContentType = new("application/json");
        }
        protected override Task SerializeToStreamAsync(Stream stream, System.Net.TransportContext? context) =>
            stream.WriteAsync(bytes).AsTask();
        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    internal sealed record LogEntry(LogLevel Level, string Message);

    internal sealed class RecordingLogger<T> : ILogger<T>
    {
        private readonly ConcurrentQueue<LogEntry> entries = new();
        internal IReadOnlyList<LogEntry> Entries => entries.ToArray();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => entries.Enqueue(new(logLevel, formatter(state, exception)));
    }
}
