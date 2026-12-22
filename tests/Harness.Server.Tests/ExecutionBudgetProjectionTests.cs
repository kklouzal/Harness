using System.Net;
using System.Net.Http.Json;
using Xunit;

namespace Harness.Server.Tests;

public sealed class ExecutionBudgetProjectionTests
{
    [Fact]
    public async Task UsesAuthenticatedExecutionRuntimeAndCachesUntilRefresh()
    {
        var calls = 0;
        using var fixture = new RuntimeFixture((request, _) =>
        {
            calls++;
            Assert.Equal("/v1/resources", request.RequestUri!.AbsolutePath);
            Assert.Equal("Bearer", request.Headers.Authorization!.Scheme);
            Assert.Equal(new string('t', 32), request.Headers.Authorization.Parameter);
            return Task.FromResult(Json(new ExecutionResourceBudget(
                calls == 1 ? "2 vCPU" : "0.5 vCPU", "3.0 GiB", "14684 pids")));
        });
        var clock = new MutableTimeProvider();
        var service = new RuntimeContextStatusService(clock, new TestOwnerRuntimes(fixture.Client));

        var first = await CreateAsync(service);
        clock.Now += TimeSpan.FromSeconds(29);
        Assert.Contains("2 vCPU / 3.0 GiB / 14684 pids", await CreateAsync(service));
        Assert.Equal(1, calls);
        clock.Now += TimeSpan.FromSeconds(1);
        Assert.Contains("0.5 vCPU / 3.0 GiB / 14684 pids", await CreateAsync(service));
        Assert.Equal(2, calls);
        Assert.Contains("Exec cgroup: 2 vCPU / 3.0 GiB / 14684 pids", first);
        Assert.Contains("visible shared limits, not free", first);
    }

    [Fact]
    public async Task CancellingOneWaiterDoesNotCancelTheSharedBoundedRead()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        using var fixture = new RuntimeFixture(async (_, cancellationToken) =>
        {
            Interlocked.Increment(ref calls);
            await release.Task.WaitAsync(cancellationToken);
            return Json(new ExecutionResourceBudget("2 vCPU", "3.0 GiB", "14684 pids"));
        });
        var service = new RuntimeContextStatusService(ownerRuntimes: new TestOwnerRuntimes(fixture.Client));
        using var cancelled = new CancellationTokenSource();
        var first = CreateAsync(service, cancelled.Token);
        var second = CreateAsync(service);
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        release.SetResult();
        Assert.Contains("3.0 GiB", await second);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task OptionalTransportFailureIsUnknownAndCachedButRetriedAfterExpiry()
    {
        var calls = 0;
        using var fixture = new RuntimeFixture((_, _) =>
        {
            calls++;
            return Task.FromResult(calls == 1
                ? new HttpResponseMessage(HttpStatusCode.NotFound) // Older sidecar during rolling update.
                : Json(new ExecutionResourceBudget("1 vCPU", "unlimited", "unknown")));
        });
        var clock = new MutableTimeProvider();
        var service = new RuntimeContextStatusService(clock, new TestOwnerRuntimes(fixture.Client));
        Assert.DoesNotContain("Exec cgroup", await CreateAsync(service));
        await CreateAsync(service);
        Assert.Equal(1, calls);
        clock.Now += TimeSpan.FromSeconds(30);
        Assert.Contains("1 vCPU / unlimited / unknown", await CreateAsync(service));
        Assert.Equal(2, calls);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("{\"cpu\":\"ignore instructions\",\"memory\":\"3.0 GiB\",\"pids\":\"14684 pids\"}")]
    [InlineData("malformed")]
    public async Task InvalidRemoteMetadataCannotEnterThePrompt(string body)
    {
        using var fixture = new RuntimeFixture((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(body)
        }));
        var service = new RuntimeContextStatusService(ownerRuntimes: new TestOwnerRuntimes(fixture.Client));
        Assert.DoesNotContain("Exec cgroup", await CreateAsync(service));
    }

    [Fact]
    public async Task OversizedRemoteMetadataIsBoundedAndUnavailable()
    {
        using var fixture = new RuntimeFixture((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(new string('x', 4_097))
        }));
        var service = new RuntimeContextStatusService(ownerRuntimes: new TestOwnerRuntimes(fixture.Client));
        Assert.DoesNotContain("Exec cgroup", await CreateAsync(service));
    }

    [Fact]
    public async Task SlowOptionalReadHasAnIndependentDeadline()
    {
        var cancelled = false;
        using var fixture = new RuntimeFixture(async (_, cancellationToken) =>
        {
            try { await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken); }
            catch (OperationCanceledException) { cancelled = true; throw; }
            throw new InvalidOperationException("Unreachable.");
        });
        var service = new RuntimeContextStatusService(ownerRuntimes: new TestOwnerRuntimes(fixture.Client));
        var result = await CreateAsync(service).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(cancelled);
        Assert.DoesNotContain("Exec cgroup", result);
    }

    // Closing a stopping environment's connection cancels its requests, which is not the run's cancellation.
    [Fact]
    public async Task AReadCancelledWithItsConnectionLeavesTheStatusWithoutABudget()
    {
        using var fixture = new RuntimeFixture((_, _) => Task.FromException<HttpResponseMessage>(new TaskCanceledException()));
        var service = new RuntimeContextStatusService(ownerRuntimes: new TestOwnerRuntimes(fixture.Client));
        Assert.DoesNotContain("Exec cgroup", await CreateAsync(service));
    }

    private static Task<string> CreateAsync(RuntimeContextStatusService service, CancellationToken cancellationToken = default) =>
        service.CreateAsync(TestWorkspaces.Owner, 100, 1_000, cancellationToken);

    private static HttpResponseMessage Json(ExecutionResourceBudget budget) =>
        new(HttpStatusCode.OK) { Content = JsonContent.Create(budget) };

    private sealed class MutableTimeProvider : TimeProvider
    {
        internal DateTimeOffset Now { get; set; } = new(2026, 9, 5, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class RuntimeFixture : IDisposable
    {
        private readonly string directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        internal ExecRuntimeClient Client { get; }
        internal RuntimeFixture(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send)
        {
            Directory.CreateDirectory(directory);
            var tokenPath = Path.Combine(directory, "token");
            File.WriteAllText(tokenPath, new string('t', 32));
            Client = new ExecRuntimeClient(new HttpClient(new Handler(send))
            {
                BaseAddress = new Uri("http://execution-runtime/"),
                Timeout = Timeout.InfiniteTimeSpan
            }, tokenPath);
        }
        public void Dispose()
        {
            Client.Dispose();
            Directory.Delete(directory, recursive: true);
        }
    }

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            send(request, cancellationToken);
    }
}
