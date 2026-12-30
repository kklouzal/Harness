using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Xunit;

namespace Harness.Server.Tests;

/// <summary>
/// Many runs at once on a provider that answers HTTP 429: they take turns at what it serves instead of asking again and again
/// (RunProviderPlaces, RunProviderPauses). The whole run worker runs, on a clock ten times as fast as the machine's.
/// </summary>
public sealed class ProviderRateLimitTests
{
    private const int Runs = 24;
    private const int RequestsPerRun = 3;
    private const int Useful = Runs * RequestsPerRun;

    // Three requests at once, two seconds each, whatever else it is sent.
    [PostgreSqlFact]
    public async Task ATeamOnAProviderThatServesThreeAtOnceSendsFewRefusedRequests()
    {
        var provider = await RunAsync(new LimitedChat(new FastClock(10)) { Concurrency = 3 });
        // One refusal for each run that had started when the first answer came, and one for each try at more than three.
        Assert.InRange(provider.Requests, Useful, Useful + Runs + 8);
    }

    // Thirty requests in each minute, and a Retry-After that says when the next minute starts.
    [PostgreSqlFact]
    public async Task ATeamOnAProviderWithAMinuteLimitWaitsAsLongAsItAsks()
    {
        var provider = await RunAsync(new LimitedChat(new FastClock(10)) { PerMinute = 30 });
        Assert.InRange(provider.Requests, Useful, Useful + Runs);
    }

    // A person's (or the main agent's) run and its 23 subagents, all queued, on a provider entry that states 24 requests at once.
    private static async Task<LimitedChat> RunAsync(LimitedChat chat)
    {
        var token = TestContext.Current.CancellationToken;
        await using var scene = await RunProviderPlacesTests.Scene.CreateAsync();
        await using (var connection = new NpgsqlConnection(scene.Cs))
        {
            await connection.OpenAsync(token);
            await using var state = new NpgsqlCommand(
                "UPDATE providers SET request_timeout_seconds=600, configuration=configuration || '{\"requestsAtOnce\":24}' WHERE id=@id", connection);
            state.Parameters.AddWithValue("id", scene.LlamaCpp);
            await state.ExecuteNonQueryAsync(token);
        }
        await using var factory = new DatabaseApplicationFactory(scene.Cs, scene.Owner, scene.Workspace, services =>
        {
            services.RemoveAll<TimeProvider>();
            services.AddSingleton<TimeProvider>(chat.Clock);
            services.RemoveAll<ProviderAdapterCatalog>();
            services.AddSingleton(new ProviderAdapterCatalog([chat]));
            services.AddHostedService<RunWorker>();
        });
        for (var i = 0; i < Runs; i++) await scene.QueueAsync(scene.LlamaCpp, subagent: i > 0);
        var watch = Stopwatch.StartNew();
        _ = factory.Services;
        factory.Services.GetRequiredService<DatabaseInitializationReadiness>().MarkReady();
        factory.Services.GetRequiredService<ServerRecoveryReadiness>().MarkJobsRecovered();
        while (await scene.CountAsync("succeeded") < Runs)
        {
            Assert.True(watch.Elapsed < TimeSpan.FromMinutes(4) && await scene.CountAsync("failed") == 0,
                $"{chat.Requests} requests, {chat.Refused} refused, {await scene.CountAsync("succeeded")} of {Runs} runs done; {await scene.ErrorsAsync()}");
            await Task.Delay(50, token);
        }
        TestContext.Current.TestOutputHelper!.WriteLine(
            $"{Runs} runs of {RequestsPerRun} requests: {chat.Requests} requests sent, {chat.Refused} refused, done after {watch.Elapsed.TotalSeconds * chat.Clock.Factor:F0} s");
        return chat;
    }

    private sealed class FastClock(int factor) : TimeProvider
    {
        private readonly DateTimeOffset _start = DateTimeOffset.UtcNow;
        private readonly long _origin = Stopwatch.GetTimestamp();
        internal int Factor => factor;
        public override long GetTimestamp() => (Stopwatch.GetTimestamp() - _origin) * factor;
        public override DateTimeOffset GetUtcNow() => _start + GetElapsedTime(0);
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            base.CreateTimer(callback, state, Scaled(dueTime), Scaled(period));
        private TimeSpan Scaled(TimeSpan time) => time > TimeSpan.Zero ? time / factor : time;
    }

    private sealed class LimitedChat(FastClock clock) : IProviderPlugin, IProviderChatCapability, IProviderTurnExecutor,
        IProviderPromptMetricsCapability, IProviderModelCatalogCapability, IProviderDeferredToolExecutionCapability, IProviderHealthCapability
    {
        private static readonly TimeSpan Answer = TimeSpan.FromSeconds(2);
        private readonly object _gate = new();
        private readonly Queue<DateTimeOffset> _minute = new();
        private int _active;
        internal FastClock Clock => clock;
        internal int Concurrency { get; init; } = int.MaxValue;
        internal int PerMinute { get; init; } = int.MaxValue;
        internal int Requests { get; private set; }
        internal int Refused { get; private set; }

        public string ProviderType => ProviderTypes.LlamaCpp;
        public IProviderTurnExecutor TurnExecutor => this;
        public ProviderPluginDescriptor Descriptor { get; } = new(ProviderTypes.LlamaCpp, "Limited chat",
            ProviderCapabilities.Chat | ProviderCapabilities.Tools | ProviderCapabilities.ModelCatalog
            | ProviderCapabilities.PromptMetrics | ProviderCapabilities.DeferredToolExecution | ProviderCapabilities.Health, []);

        public async Task<HarnessTurnResult> ExecuteTurnAsync(ProviderConfig provider, HarnessTurnRequest request, CancellationToken cancellationToken)
        {
            lock (_gate)
            {
                Requests++;
                var now = clock.GetUtcNow();
                while (_minute.TryPeek(out var oldest) && now - oldest >= TimeSpan.FromMinutes(1)) _minute.Dequeue();
                if (_active >= Concurrency || _minute.Count >= PerMinute)
                {
                    Refused++;
                    throw new ProviderHttpStatusException("The provider returned HTTP 429.", 429,
                        _minute.Count >= PerMinute ? _minute.Peek() + TimeSpan.FromMinutes(1) - now : null);
                }
                _minute.Enqueue(now);
                _active++;
            }
            try { await Task.Delay(Answer, clock, cancellationToken); }
            finally { lock (_gate) _active--; }
            var usage = new HarnessTurnUsage(10, 1, null);
            var asked = request.Messages.Count(message => message.Kind == HarnessMessageKind.ToolResult);
            return asked < RequestsPerRun - 1
                ? new(null, null, null, null, [new($"call-{asked}", "no_such_tool", $"{{\"step\":{asked}}}")], usage, HarnessFinishReason.ToolCalls)
                : new(null, null, "Done.", null, [], usage, HarnessFinishReason.Completed);
        }

        public Task<ProviderHealthStatus> GetHealthAsync(ProviderConfig provider, CancellationToken cancellationToken) =>
            Task.FromResult(new ProviderHealthStatus(ProviderHealthState.Reachable));

        private static readonly ProviderMetadata Metadata = new(new(ProviderContextState.Available, 100_000), new(ProviderCompatibilityState.Compatible, null));
        public Task<ProviderMetadata> GetMetadataAsync(ProviderConfig provider, CancellationToken cancellationToken) => Task.FromResult(Metadata);
        public Task<ProviderMetadata> GetOrchestrationMetadataAsync(ProviderConfig provider, CancellationToken cancellationToken) => Task.FromResult(Metadata);
        public Task<int> CountPromptTokensAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages, HarnessToolChoice toolChoice,
            CancellationToken cancellationToken) => Task.FromResult(10);
        public Task<int> CountPromptTokensAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages, HarnessToolChoice toolChoice,
            IReadOnlyList<HarnessToolDefinition> tools, CancellationToken cancellationToken) => Task.FromResult(10);
        public Task<int> CountPlainPromptTokensAsync(ProviderConfig provider, IReadOnlyList<HarnessMessage> messages,
            CancellationToken cancellationToken) => Task.FromResult(10);
        public Task<IReadOnlyList<ProviderModel>> ListModelsAsync(ProviderConfig provider, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<ProviderModel>>([new("test-model")]);
    }
}
