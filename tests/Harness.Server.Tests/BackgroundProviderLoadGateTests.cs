using System.Collections.Concurrent;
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
        Assert.True(await fixture.AdmitAsync(BackgroundProviderWorkload.GoalLedger));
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
            fixture.Clock.Now += BackgroundProviderLoadGate.RecheckDelay;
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
        Assert.False(await fixture.AdmitAsync(BackgroundProviderWorkload.GoalLedger));
        fixture.Clock.Now += TimeSpan.FromMinutes(1);
        fixture.Snapshot = Idle;
        Assert.True(await fixture.AdmitAsync(BackgroundProviderWorkload.GoalLedger));
        Assert.Contains("Resuming background GoalLedger", fixture.GateLog.Entries[^1].Message, StringComparison.Ordinal);
        Assert.Contains("after 60 s", fixture.GateLog.Entries[^1].Message, StringComparison.Ordinal);

        // Deferred, then nothing asked for longer than the window gap: the bound
        // counts from the next deferral, not from the stale one.
        fixture.Snapshot = Busy;
        fixture.Clock.Now += TimeSpan.FromSeconds(3);
        Assert.False(await fixture.AdmitAsync(BackgroundProviderWorkload.GoalLedger));
        fixture.Clock.Now += BackgroundProviderLoadGate.MaximumDeferral;
        Assert.False(await fixture.AdmitAsync(BackgroundProviderWorkload.GoalLedger));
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
            fixture.Clock.Now += BackgroundProviderLoadGate.RecheckDelay;
            Assert.False(await fixture.AdmitAsync(BackgroundProviderWorkload.SkillLearning));
        }
        Assert.False(await fixture.AdmitAsync(BackgroundProviderWorkload.MemoryCuration));
        fixture.Clock.Now += BackgroundProviderLoadGate.RecheckDelay;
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
            fixture.Clock.Now += BackgroundProviderLoadGate.RecheckDelay;
        }

        Assert.Equal([(int)(BackgroundProviderLoadGate.MaximumDeferral / BackgroundProviderLoadGate.RecheckDelay)],
            decisions.Select((admitted, index) => (admitted, index)).Where(item => item.admitted).Select(item => item.index));
        Assert.DoesNotContain(fixture.GateLog.Entries, entry => entry.Message.StartsWith("Resuming", StringComparison.Ordinal));
        Assert.Single(fixture.GateLog.Entries, entry => entry.Level == LogLevel.Warning);
    }

    [Fact]
    public async Task StatisticsAreSharedAcrossWorkloadsWithinTheirLifetime()
    {
        var fixture = new Fixture(Busy);
        foreach (var workload in Enum.GetValues<BackgroundProviderWorkload>())
            Assert.False(await fixture.AdmitAsync(workload));
        Assert.Single(fixture.Handler.Paths);
    }

    private sealed class Fixture
    {
        internal Fixture(string snapshot) : this((Func<HttpRequestMessage, HttpResponseMessage>?)null) => Snapshot = snapshot;

        internal Fixture(Func<HttpRequestMessage, HttpResponseMessage>? respond)
        {
            Handler = new(respond ?? (_ => TensorFoldServerStatsTests.Json(Snapshot)));
            Gate = new(new TensorFoldServerStatsReader(Handler, new TensorFoldServerStatsTests.RecordingLogger(), Clock),
                GateLog, Clock);
        }

        internal string Snapshot { get; set; } = "";
        internal TensorFoldServerStatsTests.ManualClock Clock { get; } = new();
        internal TensorFoldServerStatsTests.Handler Handler { get; }
        internal GateLogger GateLog { get; } = new();
        internal BackgroundProviderLoadGate Gate { get; }
        internal ProviderConfig Provider { get; } = TensorFoldContextServiceTests.Provider();

        internal Task<bool> AdmitAsync(BackgroundProviderWorkload workload) =>
            Gate.TryAdmitAsync(Provider, workload, TestContext.Current.CancellationToken);
    }

    internal sealed class GateLogger : ILogger<BackgroundProviderLoadGate>
    {
        private readonly ConcurrentQueue<TensorFoldServerStatsTests.LogEntry> entries = new();
        internal IReadOnlyList<TensorFoldServerStatsTests.LogEntry> Entries => entries.ToArray();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => entries.Enqueue(new(logLevel, formatter(state, exception)));
    }
}
