using System.Net;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Harness.Server.Tests;

public sealed class BackgroundProviderLoadGateTests
{
    private const string Idle = """{"schema_version":1,"limits":{"lanes":4},"load":{"requests_in_flight":0,"requests_running":0,"requests_waiting":0,"held_for_memory":false}}""";
    private const string Busy = """{"schema_version":1,"limits":{"lanes":4},"load":{"requests_in_flight":1,"requests_running":1,"requests_waiting":0,"held_for_memory":false}}""";

    [Fact]
    public async Task OtherProvidersAreNeverGatedOrProbed()
    {
        var fixture = new Fixture(Busy);
        foreach (var type in new[] { ProviderTypes.LlamaCpp, ProviderTypes.Vllm, ProviderTypes.Codex })
            Assert.True(await fixture.Gate.TryAdmitAsync(fixture.Provider with { Type = type },
                BackgroundProviderWorkload.SkillLearning, TestContext.Current.CancellationToken));
        Assert.Empty(fixture.Handler.Paths);
    }

    // Production TensorFold 0.6.6 has no statistics route: no gating, no failure.
    [Theory]
    [InlineData(404)]
    [InlineData(500)]
    public async Task MissingOrUnusableStatisticsAdmit(int status)
    {
        var fixture = new Fixture(_ => new HttpResponseMessage((HttpStatusCode)status));
        Assert.True(await fixture.AdmitAsync(BackgroundProviderWorkload.MemoryCuration));
        Assert.Single(fixture.Handler.Paths);
        Assert.DoesNotContain(fixture.GateLog.Entries, entry => entry.Message.Contains("Deferring", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("""{"schema_version":1}""")]
    [InlineData("""{"schema_version":1,"limits":{"lanes":4},"load":{"requests_in_flight":0,"requests_running":0,"requests_waiting":0}}""")]
    public async Task IdleOrUnknownLoadAdmits(string snapshot)
    {
        var fixture = new Fixture(snapshot);
        Assert.True(await fixture.AdmitAsync(BackgroundProviderWorkload.MemoryCuration));
        Assert.Empty(fixture.GateLog.Entries);
    }

    [Theory]
    [InlineData("""{"schema_version":1,"load":{"requests_running":1}}""")]
    [InlineData("""{"schema_version":1,"load":{"requests_waiting":2}}""")]
    [InlineData("""{"schema_version":1,"load":{"requests_in_flight":1}}""")]
    [InlineData("""{"schema_version":1,"load":{"held_for_memory":true}}""")]
    public async Task AnyRequestOrMemoryHoldDefers(string snapshot)
    {
        var fixture = new Fixture(snapshot);
        Assert.False(await fixture.AdmitAsync(BackgroundProviderWorkload.MemoryMaintenance));
        var entry = Assert.Single(fixture.GateLog.Entries);
        Assert.Equal(LogLevel.Information, entry.Level);
        Assert.Contains("Deferring background MemoryMaintenance on TensorFold http://provider.invalid", entry.Message, StringComparison.Ordinal);
    }

    // Bounded deferral: continuous load admits one job per window, then restarts it.
    [Fact]
    public async Task ContinuousLoadAdmitsOneJobPerWindowAndLogsOnlyTransitions()
    {
        var fixture = new Fixture(Busy);
        var decisions = new List<bool>();
        var elapsed = TimeSpan.Zero;
        while (elapsed <= BackgroundProviderLoadGate.MaximumDeferral * 2 + BackgroundProviderLoadGate.RecheckDelay)
        {
            decisions.Add(await fixture.AdmitAsync(BackgroundProviderWorkload.SkillLearning));
            fixture.Clock.Advance(BackgroundProviderLoadGate.RecheckDelay);
            elapsed += BackgroundProviderLoadGate.RecheckDelay;
        }

        var perWindow = (int)(BackgroundProviderLoadGate.MaximumDeferral / BackgroundProviderLoadGate.RecheckDelay);
        Assert.Equal([perWindow, 2 * perWindow + 1],
            decisions.Select((admitted, index) => (admitted, index)).Where(item => item.admitted).Select(item => item.index));
        Assert.Equal([LogLevel.Information, LogLevel.Warning, LogLevel.Information, LogLevel.Warning],
            fixture.GateLog.Entries.Select(entry => entry.Level));
        Assert.Contains("after 10.0 min of deferral although it reports 1 in flight, 1/4 lanes running, 0 waiting",
            fixture.GateLog.Entries[1].Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task IdleReadingEndsTheWindowAndASilentGapStartsANewOne()
    {
        var fixture = new Fixture(Busy);
        Assert.False(await fixture.AdmitAsync(BackgroundProviderWorkload.MemoryCuration));
        fixture.Clock.Advance(TimeSpan.FromMinutes(1));
        fixture.Snapshot = Idle;
        Assert.True(await fixture.AdmitAsync(BackgroundProviderWorkload.MemoryCuration));
        Assert.Contains("Resuming background MemoryCuration", fixture.GateLog.Entries[^1].Message, StringComparison.Ordinal);
        Assert.Contains("after 60 s", fixture.GateLog.Entries[^1].Message, StringComparison.Ordinal);

        // Deferred, then nothing asked for longer than the window gap: the bound
        // counts from the next deferral, not from the stale one.
        fixture.Snapshot = Busy;
        fixture.Clock.Advance(TimeSpan.FromSeconds(3));
        Assert.False(await fixture.AdmitAsync(BackgroundProviderWorkload.MemoryCuration));
        fixture.Clock.Advance(BackgroundProviderLoadGate.MaximumDeferral);
        Assert.False(await fixture.AdmitAsync(BackgroundProviderWorkload.MemoryCuration));
        Assert.Equal(3, fixture.GateLog.Entries.Count(entry => entry.Message.StartsWith("Deferring", StringComparison.Ordinal)));
        Assert.DoesNotContain(fixture.GateLog.Entries, entry => entry.Level == LogLevel.Warning);
    }

    [Fact]
    public async Task WorkloadsHaveIndependentWindows()
    {
        var fixture = new Fixture(Busy);
        Assert.False(await fixture.AdmitAsync(BackgroundProviderWorkload.SkillLearning));
        for (var step = 0; step < 19; step++)
        {
            fixture.Clock.Advance(BackgroundProviderLoadGate.RecheckDelay);
            Assert.False(await fixture.AdmitAsync(BackgroundProviderWorkload.SkillLearning));
        }
        Assert.False(await fixture.AdmitAsync(BackgroundProviderWorkload.MemoryCuration));
        fixture.Clock.Advance(BackgroundProviderLoadGate.RecheckDelay);
        Assert.True(await fixture.AdmitAsync(BackgroundProviderWorkload.SkillLearning));
        Assert.False(await fixture.AdmitAsync(BackgroundProviderWorkload.MemoryCuration));
    }

    // Path-prefixed roots on one authority are distinct servers with their own
    // statistics: an idle one must not keep ending (and so unbounding) the busy
    // one's deferral window.
    [Fact]
    public async Task ServersSharingAnAuthorityKeepSeparateDeferralWindows()
    {
        var fixture = new Fixture(request => TensorFoldServerStatsTests.Json(
            request.RequestUri!.AbsolutePath.StartsWith("/busy/", StringComparison.Ordinal) ? Busy : Idle));
        var busy = TensorFoldContextServiceTests.Provider("http://provider.invalid/busy/v1/");
        var idle = TensorFoldContextServiceTests.Provider("http://provider.invalid/idle/v1/");
        var token = TestContext.Current.CancellationToken;
        var decisions = new List<bool>();
        for (var elapsed = TimeSpan.Zero; elapsed <= BackgroundProviderLoadGate.MaximumDeferral;
             elapsed += BackgroundProviderLoadGate.RecheckDelay)
        {
            decisions.Add(await fixture.Gate.TryAdmitAsync(busy, BackgroundProviderWorkload.SkillLearning, token));
            Assert.True(await fixture.Gate.TryAdmitAsync(idle, BackgroundProviderWorkload.SkillLearning, token));
            fixture.Clock.Advance(BackgroundProviderLoadGate.RecheckDelay);
        }

        Assert.Equal([(int)(BackgroundProviderLoadGate.MaximumDeferral / BackgroundProviderLoadGate.RecheckDelay)],
            decisions.Select((admitted, index) => (admitted, index)).Where(item => item.admitted).Select(item => item.index));
        Assert.DoesNotContain(fixture.GateLog.Entries, entry => entry.Message.StartsWith("Resuming", StringComparison.Ordinal));
        Assert.Single(fixture.GateLog.Entries, entry => entry.Level == LogLevel.Warning);
    }

    // N1: the 10-minute bound is a monotonic duration. A backward wall-clock step
    // (an NTP correction) must not stretch the deferral by the size of the step.
    [Fact]
    public async Task AWallClockStepDoesNotStretchTheDeferralBound()
    {
        var fixture = new Fixture(Busy);
        Assert.False(await fixture.AdmitAsync(BackgroundProviderWorkload.SkillLearning));
        fixture.Clock.StepWallClock(TimeSpan.FromHours(-1));
        var rechecks = (int)(BackgroundProviderLoadGate.MaximumDeferral / BackgroundProviderLoadGate.RecheckDelay);
        for (var recheck = 1; recheck < rechecks; recheck++)
        {
            fixture.Clock.Advance(BackgroundProviderLoadGate.RecheckDelay);
            Assert.False(await fixture.AdmitAsync(BackgroundProviderWorkload.SkillLearning));
        }
        fixture.Clock.Advance(BackgroundProviderLoadGate.RecheckDelay);
        Assert.True(await fixture.AdmitAsync(BackgroundProviderWorkload.SkillLearning));
        Assert.Equal(LogLevel.Warning, fixture.GateLog.Entries[^1].Level);
    }

    // M6: at most MaximumTrackedWindows deferral windows are kept; the one
    // deferred least recently is forgotten first and starts a new window.
    [Fact]
    public async Task TheDeferralWindowTableIsBounded()
    {
        var fixture = new Fixture(Busy);
        var token = TestContext.Current.CancellationToken;
        ProviderConfig Server(int index) => TensorFoldContextServiceTests.Provider($"http://provider.invalid/s{index}/v1/");
        int Deferring() => fixture.GateLog.Entries.Count(entry => entry.Message.StartsWith("Deferring", StringComparison.Ordinal));

        for (var index = 0; index <= BackgroundProviderLoadGate.MaximumTrackedWindows; index++)
        {
            Assert.False(await fixture.Gate.TryAdmitAsync(Server(index), BackgroundProviderWorkload.MemoryCuration, token));
            fixture.Clock.Advance(TimeSpan.FromMilliseconds(1));
        }
        Assert.Equal(BackgroundProviderLoadGate.MaximumTrackedWindows + 1, Deferring());

        // Server 0's window was evicted for the newest one; server 2's is still open.
        Assert.False(await fixture.Gate.TryAdmitAsync(Server(0), BackgroundProviderWorkload.MemoryCuration, token));
        Assert.Equal(BackgroundProviderLoadGate.MaximumTrackedWindows + 2, Deferring());
        Assert.False(await fixture.Gate.TryAdmitAsync(Server(2), BackgroundProviderWorkload.MemoryCuration, token));
        Assert.Equal(BackgroundProviderLoadGate.MaximumTrackedWindows + 2, Deferring());
    }

    [Fact]
    public async Task StatisticsAreSharedAcrossWorkloadsWithinTheirLifetime()
    {
        var fixture = new Fixture(Busy);
        foreach (var workload in Enum.GetValues<BackgroundProviderWorkload>())
            Assert.False(await fixture.AdmitAsync(workload));
        Assert.Single(fixture.Handler.Paths);
    }

    // A provider that is down (the shared outage tracker) defers every background workload, any provider type and
    // without the 10-minute bound, and sends it nothing; a job whose own call finds it down reports the outage.
    [Fact]
    public async Task AProviderThatIsDownDefersBackgroundWorkUntilItAnswers()
    {
        var probe = new ProviderOutageTests.ScriptedProbe();
        var time = new ManualTimeProvider(DateTimeOffset.UtcNow);
        await using var tracker = new ProviderOutageTracker(probe, new ProviderOutageTests.RecordingOutageStore(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<ProviderOutageTracker>.Instance, time);
        var handler = new TensorFoldServerStatsTests.Handler(_ => TensorFoldServerStatsTests.Json(Idle));
        var clock = new TensorFoldServerStatsTests.ManualClock();
        var gate = new BackgroundProviderLoadGate(new TensorFoldServerStatsReader(handler,
            new TensorFoldServerStatsTests.RecordingLogger<TensorFoldServerStatsReader>(), clock),
            new TensorFoldServerStatsTests.RecordingLogger<BackgroundProviderLoadGate>(), clock, tracker);
        var llama = TensorFoldContextServiceTests.Provider() with { Type = ProviderTypes.LlamaCpp };
        var token = TestContext.Current.CancellationToken;
        Assert.True(await gate.TryAdmitAsync(llama, BackgroundProviderWorkload.SkillLearning, token));

        // Not outages: a 400, a timeout (background calls wait behind foreground work), a native provider.
        Assert.False(await gate.DeferForOutageAsync(llama, Guid.NewGuid(), new ProviderHttpStatusException("x", 400, null), token));
        Assert.False(await gate.DeferForOutageAsync(llama, Guid.NewGuid(),
            new ProviderUnavailableException("x", new TaskCanceledException()), token));
        Assert.False(await gate.DeferForOutageAsync(llama with { Type = ProviderTypes.Codex }, Guid.NewGuid(),
            new ProviderTransientCompletionException(503), token));
        Assert.False(tracker.IsDown(llama.Id));

        Assert.True(await gate.DeferForOutageAsync(llama, Guid.NewGuid(), new ProviderTransientCompletionException(503), token));
        Assert.True(tracker.IsDown(llama.Id));
        foreach (var workload in Enum.GetValues<BackgroundProviderWorkload>())
            Assert.False(await gate.TryAdmitAsync(llama, workload, token));
        // Far past the load deferral bound, still deferred: only the outage's probe ends it.
        clock.Advance(BackgroundProviderLoadGate.MaximumDeferral * 3);
        Assert.False(await gate.TryAdmitAsync(llama, BackgroundProviderWorkload.MemoryCuration, token));
        Assert.Empty(handler.Paths);

        probe.Next(llama.Id, ProviderProbeResult.Up(llama));
        await ProviderOutageTests.Armed(time, tracker, llama.Id);
        time.Advance(TimeSpan.FromSeconds(30));
        await ProviderOutageTests.Eventually(() => !tracker.IsDown(llama.Id));
        Assert.True(await gate.TryAdmitAsync(llama, BackgroundProviderWorkload.MemoryCuration, token));
    }

    private sealed class Fixture
    {
        internal Fixture(string snapshot) : this((Func<HttpRequestMessage, HttpResponseMessage>?)null) => Snapshot = snapshot;

        internal Fixture(Func<HttpRequestMessage, HttpResponseMessage>? respond)
        {
            Handler = new(respond ?? (_ => TensorFoldServerStatsTests.Json(Snapshot)));
            Gate = new(new TensorFoldServerStatsReader(Handler,
                new TensorFoldServerStatsTests.RecordingLogger<TensorFoldServerStatsReader>(), Clock), GateLog, Clock);
        }

        internal string Snapshot { get; set; } = "";
        internal TensorFoldServerStatsTests.ManualClock Clock { get; } = new();
        internal TensorFoldServerStatsTests.Handler Handler { get; }
        internal TensorFoldServerStatsTests.RecordingLogger<BackgroundProviderLoadGate> GateLog { get; } = new();
        internal BackgroundProviderLoadGate Gate { get; }
        internal ProviderConfig Provider { get; } = TensorFoldContextServiceTests.Provider();

        internal Task<bool> AdmitAsync(BackgroundProviderWorkload workload) =>
            Gate.TryAdmitAsync(Provider, workload, TestContext.Current.CancellationToken);
    }
}
