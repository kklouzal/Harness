using System.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Renci.SshNet;
using Xunit;

namespace Harness.Server.Tests;

/// <summary>
/// The relay's cost (ledger review/ssh-20261106, P3): a direct SSH.NET connection against the same local sshd, and
/// the production path through the loopback SOCKS5 relay and the sidecar's Unix-socket relay route. Opt-in, because
/// it measures rather than asserts: HARNESS_SSH_BENCH=1. Results go to the test output.
/// </summary>
public sealed class SshRelayBenchmark
{
    private const int Warmup = 10;
    private const int Iterations = 100;
    private const long BulkBytes = 64L * 1024 * 1024;

    [Fact]
    public async Task MeasureDirectAndRelayedSessions()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("HARNESS_SSH_BENCH") == "1" && SshdServer.Available,
            "Set HARNESS_SSH_BENCH=1 on a host with OpenSSH server to measure.");
        await using var server = await SshdServer.StartAsync();
        await using var runtime = await RelayRuntime.StartAsync();
        await using var relay = new SshProxyRelay(NullLogger<SshProxyRelay>.Instance);
        var sessions = new SshSessions(relay);
        var (material, publicKey) = SshKeys.Generate(SshKeys.GenerateEd25519);
        await server.AuthorizeAsync(publicKey.Line);
        using var key = SshKeys.Open(material);
        var host = new SshHostRecord(Guid.NewGuid(), "bench", "127.0.0.1", server.Port, server.User, Guid.NewGuid(), "k", "linux", [], "", true,
            null, null, null, null, null, 1, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);

        async Task<SshClient> Direct()
        {
            var client = new SshClient(new ConnectionInfo("127.0.0.1", server.Port, server.User, new PrivateKeyAuthenticationMethod(server.User, key)));
            await client.ConnectAsync(CancellationToken.None);
            return client;
        }
        async Task<SshClient> Relayed()
        {
            var (client, _, failure) = await sessions.ConnectAsync(runtime, host, key, _ => true, CancellationToken.None);
            Assert.Null(failure);
            return client!;
        }

        var lines = new List<string>();
        var output = new Recorder(TestContext.Current.TestOutputHelper!, lines);
        // Interleaved so drift and cache state affect both paths alike.
        var direct = new List<double>();
        var relayed = new List<double>();
        for (var index = 0; index < Warmup + Iterations; index++)
        {
            foreach (var (connect, samples) in new (Func<Task<SshClient>>, List<double>)[] { (Direct, direct), (Relayed, relayed) })
            {
                var watch = Stopwatch.StartNew();
                using (var client = await connect())
                {
                    var outcome = await SshSessions.ExecuteAsync(client, host, "true", TimeSpan.FromSeconds(30), 1024, 1024, CancellationToken.None);
                    Assert.Equal(SshStatuses.Ok, outcome.Status);
                }
                if (index >= Warmup) samples.Add(watch.Elapsed.TotalMilliseconds);
            }
        }
        output.WriteLine($"connect+exec(true)+close, n={Iterations} each, interleaved after {Warmup} warmups");
        output.WriteLine($"direct  ms: {Summary(direct)}");
        output.WriteLine($"relayed ms: {Summary(relayed)}");
        var deltas = direct.Zip(relayed, (d, r) => r - d).ToList();
        output.WriteLine($"paired relayed-direct ms: {Summary(deltas)}");

        foreach (var (name, connect) in new[] { ("direct", (Func<Task<SshClient>>)Direct), ("relayed", Relayed) })
        {
            var rates = new List<double>();
            for (var run = 0; run < 5; run++)
            {
                using var client = await connect();
                var watch = Stopwatch.StartNew();
                var outcome = await SshSessions.ExecuteAsync(client, host, $"head -c {BulkBytes} /dev/zero", TimeSpan.FromMinutes(2), 1024, 1024, CancellationToken.None);
                Assert.Equal(BulkBytes, outcome.Stdout!.TotalBytes);
                rates.Add(BulkBytes / 1048576.0 / watch.Elapsed.TotalSeconds);
            }
            output.WriteLine($"{name} bulk stdout MiB/s over {BulkBytes / 1048576} MiB x5: {Summary(rates)}");
        }
        if (Environment.GetEnvironmentVariable("HARNESS_SSH_BENCH_OUT") is { Length: > 0 } path) await File.WriteAllLinesAsync(path, lines);
    }

    private sealed class Recorder(ITestOutputHelper inner, List<string> lines)
    {
        internal void WriteLine(string line)
        {
            inner.WriteLine(line);
            lines.Add(line);
        }
    }

    private static string Summary(List<double> values)
    {
        var sorted = values.Order().ToArray();
        double At(double q) => sorted[Math.Min(sorted.Length - 1, (int)Math.Ceiling(q * sorted.Length) - 1)];
        return $"min {sorted[0]:0.00} p50 {At(0.5):0.00} p90 {At(0.9):0.00} p99 {At(0.99):0.00} max {sorted[^1]:0.00} mean {values.Average():0.00}";
    }
}
