using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

// Opt-in diagnostic: replays a private Wiki fixture through the real consolidation coordinator (routing, plan
// admission, validators and corrections) on the test database against a real TensorFold provider. Inputs and the
// captured provider exchange stay in the caller's private directory.
public sealed partial class MemoryMaintenanceStorePostgreSqlTests
{
    public sealed class ConsolidationReplay(ITestOutputHelper output)
    {
        [PostgreSqlFact]
        public async Task ReplayThroughTheRealCoordinator()
        {
            var inputPath = Environment.GetEnvironmentVariable("HARNESS_TEST_CONSOLIDATION_REPLAY_INPUT");
            var outputPath = Environment.GetEnvironmentVariable("HARNESS_TEST_CONSOLIDATION_REPLAY_OUTPUT");
            var endpoint = Environment.GetEnvironmentVariable("HARNESS_TEST_TENSORFOLD_BASE_URL");
            var model = Environment.GetEnvironmentVariable("HARNESS_TEST_TENSORFOLD_MODEL");
            if (string.IsNullOrWhiteSpace(inputPath) || string.IsNullOrWhiteSpace(outputPath)
                || string.IsNullOrWhiteSpace(endpoint) || string.IsNullOrWhiteSpace(model))
                Assert.Skip("Set HARNESS_TEST_CONSOLIDATION_REPLAY_INPUT/OUTPUT and HARNESS_TEST_TENSORFOLD_BASE_URL/MODEL.");
            var token = TestContext.Current.CancellationToken;
            var maximumCalls = int.TryParse(Environment.GetEnvironmentVariable("HARNESS_TEST_CONSOLIDATION_REPLAY_CALLS"), out var calls)
                ? Math.Clamp(calls, 1, 6) : 2;
            var directory = Path.Combine(outputPath, DateTime.UtcNow.ToString("yyyyMMddTHHmmss") + "-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(directory);
            using var input = JsonDocument.Parse(await File.ReadAllBytesAsync(inputPath, token));
            var connectionString = InstanceScope.ConnectionString!;
            var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(
                connectionString, $"consolidation-replay-{Guid.NewGuid():N}", "Consolidation Replay"));
            var agent = Guid.NewGuid();
            try
            {
                await InsertAgent(connectionString, owner.Id, agent);
                var wiki = new MemoryWikiStore(connectionString);
                foreach (var page in input.RootElement.GetProperty("pages").EnumerateArray())
                    await wiki.UpsertAsync(owner.Id, agent, page.GetProperty("path").GetString()!,
                        page.GetProperty("title").GetString()!, page.GetProperty("markdown").GetString()!);
                Assert.True(ProviderConfig.TryNormalizeBaseUrl(endpoint, out var baseUrl));
                var provider = new ProviderConfig(Guid.NewGuid(), owner.Id, "Consolidation replay", ProviderTypes.TensorFold,
                    baseUrl!, model!, TimeSpan.FromMinutes(15), true, 0, ConfigurationJson: ThinkingTestConfiguration.Boolean);
                var handler = new CaptureHandler(directory, maximumCalls);
                var adapters = new ProviderAdapterCatalog([TensorFoldProviderAdapterTests.CreateAdapter(new TestHttpClientFactory(handler))]);
                var logger = new CapturingLogger();
                var coordinator = new MemoryMaintenanceCoordinator(
                    new MemoryMaintenanceStore(connectionString, MaintenanceTestClock.Shared),
                    new TestProviderRegistry(provider), adapters, logger);
                for (var unit = 0; unit < 40 && handler.Generations < maximumCalls; unit++)
                {
                    var result = await coordinator.ProcessOneAsync(token);
                    if (!result.Claimed && unit > 2 && handler.Generations == 0) break;
                }
                await File.WriteAllTextAsync(Path.Combine(directory, "result.json"),
                    JsonSerializer.Serialize(new { generations = handler.Generations, logs = logger.Lines }), token);
                output.WriteLine("Artifacts: {0}", directory);
            }
            finally
            {
                await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
            }
        }

        private sealed class CaptureHandler(string directory, int maximumCalls) : DelegatingHandler(new HttpClientHandler())
        {
            private int sequence;
            internal int Generations;
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
            {
                var completion = request.RequestUri!.AbsolutePath.EndsWith("/chat/completions", StringComparison.Ordinal);
                var prefix = Path.Combine(directory, $"{Interlocked.Increment(ref sequence):D3}");
                if (completion)
                {
                    Assert.InRange(Interlocked.Increment(ref Generations), 1, maximumCalls);
                    await File.WriteAllBytesAsync(prefix + "-request.json", await request.Content!.ReadAsByteArrayAsync(token), token);
                }
                var response = await base.SendAsync(request, token);
                if (completion)
                {
                    await response.Content.LoadIntoBufferAsync(HarnessProviderLimits.MaxProviderResponseBytes, token);
                    await File.WriteAllBytesAsync(prefix + "-response.json", await response.Content.ReadAsByteArrayAsync(token), token);
                }
                return response;
            }
        }

        private sealed class CapturingLogger : Microsoft.Extensions.Logging.ILogger<MemoryMaintenanceCoordinator>
        {
            internal List<string> Lines { get; } = [];
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;
            public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId,
                TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                lock (Lines) Lines.Add($"{logLevel}: {formatter(state, exception)}");
            }
        }
    }
}
