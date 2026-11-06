using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Harness.Server.Tests;

// The global bound on media in memory (review/companion-20261102/media-ceiling.md): what fits runs,
// what does not waits in order for a bounded time, and a refusal is clear and costs nothing.
public sealed class MediaMemoryGateTests
{
    private const long MiB = 1024 * 1024;
    private static readonly TimeSpan Long = TimeSpan.FromMinutes(5);
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task TheDefaultBudgetAdmitsTwoUploadsAtTheCeilingAndNotAThird()
    {
        var gate = new MediaMemoryGate();
        // An upload weighs its whole request, so the file's multipart overhead has to fit too.
        using var first = await gate.AcquireAsync(AttachmentLimits.MaxMultipartBytes, Long, Token);
        using var second = await gate.AcquireAsync(AttachmentLimits.MaxMultipartBytes, Long, Token);
        Assert.NotNull(first);
        Assert.NotNull(second);
        Assert.Null(await gate.AcquireAsync(1, TimeSpan.FromMilliseconds(20), Token));
        Assert.Equal(2 * AttachmentLimits.MaxMultipartBytes, gate.HeldBytes);
    }

    [Fact]
    public async Task ReleasingLetsTheNextInOrderProceedAndALeaseReleasesOnce()
    {
        var gate = new MediaMemoryGate(100 * MiB);
        var first = await gate.AcquireAsync(100 * MiB, Long, Token);
        var waiting = gate.AcquireAsync(60 * MiB, Long, Token);
        var behind = gate.AcquireAsync(30 * MiB, Long, Token);
        Assert.False(waiting.IsCompleted);
        first!.Dispose();
        first.Dispose();
        using var granted = await waiting;
        using var alsoGranted = await behind;
        Assert.NotNull(granted);
        Assert.NotNull(alsoGranted);
        Assert.Equal(90 * MiB, gate.HeldBytes);
    }

    [Fact]
    public async Task ASmallFileDoesNotOvertakeALargeOneWaiting()
    {
        var gate = new MediaMemoryGate(100 * MiB);
        var first = await gate.AcquireAsync(50 * MiB, Long, Token);
        var large = gate.AcquireAsync(80 * MiB, Long, Token);
        var small = gate.AcquireAsync(MiB, Long, Token);
        await Task.Delay(50, Token);
        Assert.False(small.IsCompleted);
        first!.Dispose();
        (await large)!.Dispose();
        (await small)!.Dispose();
        Assert.Equal(0, gate.HeldBytes);
    }

    [Fact]
    public async Task AWaiterThatGivesUpLetsTheOneBehindItIn()
    {
        var gate = new MediaMemoryGate(100 * MiB);
        using var held = await gate.AcquireAsync(50 * MiB, Long, Token);
        var large = gate.AcquireAsync(80 * MiB, TimeSpan.FromMilliseconds(20), Token);
        var small = gate.AcquireAsync(MiB, Long, Token);
        Assert.Null(await large);
        using var granted = await small;
        Assert.NotNull(granted);
        Assert.Equal(51 * MiB, gate.HeldBytes);
    }

    [Fact]
    public async Task CancellingAWaiterHoldsNothing()
    {
        var gate = new MediaMemoryGate(100 * MiB);
        using var held = await gate.AcquireAsync(100 * MiB, Long, Token);
        using var cancellation = new CancellationTokenSource();
        var waiting = gate.AcquireAsync(MiB, Long, cancellation.Token);
        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        Assert.Equal(100 * MiB, gate.HeldBytes);
    }

    [Fact]
    public async Task TheQueueIsBounded()
    {
        var gate = new MediaMemoryGate(100 * MiB, maximumWaiters: 2);
        using var held = await gate.AcquireAsync(100 * MiB, Long, Token);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var waiting = new[] { gate.AcquireAsync(MiB, Long, cancellation.Token), gate.AcquireAsync(MiB, Long, cancellation.Token) };
        Assert.Null(await gate.AcquireAsync(MiB, Long, Token));
        await cancellation.CancelAsync();
        foreach (var task in waiting) await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
    }

    // A Cloak download costs the server about 1.58 GiB at the ceiling, more per file byte than a view (1.46 GiB), so
    // it leases its cost in the budget's view units: two at once, or one beside a view at the ceiling, would pass the
    // ~2.9 GiB two views reach. Smaller media still runs beside it.
    [Fact]
    public async Task ACloakDownloadLeasesItsMeasuredCostSoItTakesTurnsWithAnotherOrACeilingView()
    {
        Assert.Equal(AttachmentLimits.MediaCeilingBytes, MediaMemoryGate.WeightOfCost(MediaMemoryGate.CeilingViewCostBytes));
        Assert.True(CloakDownloadMemory.Weight * MediaMemoryGate.CeilingViewCostBytes
            >= CloakDownloadMemory.PeakBytes * AttachmentLimits.MediaCeilingBytes);
        var gate = new MediaMemoryGate();
        using (var download = await gate.AcquireAsync(CloakDownloadMemory.Weight, Long, Token))
        {
            Assert.NotNull(download);
            Assert.Null(await gate.AcquireAsync(CloakDownloadMemory.Weight, TimeSpan.FromMilliseconds(20), Token));
            Assert.Null(await gate.AcquireAsync(AttachmentLimits.MediaCeilingBytes, TimeSpan.FromMilliseconds(20), Token));
            using var view = await gate.AcquireAsync(200 * MiB, TimeSpan.FromMilliseconds(20), Token);
            Assert.NotNull(view);
        }
        Assert.Equal(0, gate.HeldBytes);
    }

    [Fact]
    public async Task AFileLargerThanTheBudgetRunsAlone()
    {
        var gate = new MediaMemoryGate(100 * MiB);
        using var large = await gate.AcquireAsync(400 * MiB, Long, Token);
        Assert.NotNull(large);
        Assert.Null(await gate.AcquireAsync(MiB, TimeSpan.FromMilliseconds(20), Token));
    }

    [Fact]
    public async Task ManyConcurrentRequestsNeverExceedTheBudget()
    {
        var gate = new MediaMemoryGate(100 * MiB, maximumWaiters: 1000);
        var over = 0;
        await Task.WhenAll(Enumerable.Range(0, 200).Select(async index =>
        {
            using var lease = await gate.AcquireAsync((index % 7 + 1) * 10 * MiB, Long, Token);
            Assert.NotNull(lease);
            if (gate.HeldBytes > 100 * MiB) Interlocked.Increment(ref over);
            await Task.Yield();
        }));
        Assert.Equal(0, over);
        Assert.Equal(0, gate.HeldBytes);
    }

    [Fact]
    public async Task MediaViewIsRefusedAsRetryableBeforeReadingAndHoldsItsLeaseUntilReleased()
    {
        var workspace = Directory.CreateTempSubdirectory("harness-media-gate-").FullName;
        try
        {
            // 1x1 PNG.
            var png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNkYPhfDwAChwGA60e6kgAAAABJRU5ErkJggg==");
            await File.WriteAllBytesAsync(Path.Combine(workspace, "a.png"), png, Token);
            var gate = new MediaMemoryGate(1024);
            var admission = new MediaAdmission(TestWorkspaces.Create(workspace), new TestOwnerRuntimes(), new ConfigurationBuilder().Build(), TimeProvider.System, memory: gate);
            using var leases = new MediaMemoryLeases();

            var viewed = await MediaViewTool.ReadAsync("a.png", workspace, true, false, Token, false, admission,
                MediaLimits.Resolve("{}", null), Claim(), Guid.NewGuid(), leases);
            Assert.NotNull(viewed.Image);
            Assert.True(gate.HeldBytes > 0, "the result still holds the file until the next request has been served");

            leases.ReleaseAll();
            Assert.Equal(0, gate.HeldBytes);

            // A full queue answers at once. The waiting path is the same refusal after MediaMemoryGate.ToolWait.
            var full = new MediaMemoryGate(1024, maximumWaiters: 0);
            using var held = await full.AcquireAsync(1024, Long, Token);
            var busy = new MediaAdmission(TestWorkspaces.Create(workspace), new TestOwnerRuntimes(), new ConfigurationBuilder().Build(), TimeProvider.System, memory: full);
            var refusal = await Assert.ThrowsAsync<MediaRefusalException>(() => MediaViewTool.ReadAsync("a.png", workspace, true, false, Token, false, busy,
                MediaLimits.Resolve("{}", null), Claim(), Guid.NewGuid(), leases));
            Assert.Equal(NodeErrors.MediaBusy, refusal.Code);
            using var receipt = JsonDocument.Parse(refusal.ToolResult());
            Assert.True(receipt.RootElement.GetProperty("retryable").GetBoolean());
            Assert.False(receipt.RootElement.GetProperty("executed").GetBoolean());
            Assert.Contains("Retry", receipt.RootElement.GetProperty("error").GetString());
        }
        finally { Directory.Delete(workspace, recursive: true); }
    }

    [PostgreSqlFact]
    public async Task ABusyServerAnswersRetryableUploadAndDownloadRefusalsAndRecovers()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(connectionString, $"media-gate-{Guid.NewGuid():N}", "Media Gate"));
        var workspace = Directory.CreateTempSubdirectory("harness-media-gate-").FullName;
        try
        {
            await using var factory = new DatabaseApplicationFactory(connectionString, owner, workspace);
            using var client = factory.CreateClient();
            var conversation = await PostgresTestSupport.CreateConversation(client);
            var gate = factory.Services.GetRequiredService<MediaMemoryGate>();
            var uri = $"/api/conversations/{conversation.Id}/attachments";
            static MultipartFormDataContent Body()
            {
                var body = new MultipartFormDataContent();
                var file = new ByteArrayContent("gate"u8.ToArray());
                file.Headers.ContentType = new("text/plain");
                body.Add(file, "file", "notes.txt");
                return body;
            }

            using var uploaded = await client.PostAsync(uri, Body(), Token);
            Assert.Equal(HttpStatusCode.Created, uploaded.StatusCode);
            var attachment = await uploaded.Content.ReadFromJsonAsync<JsonElement>(Token);
            Assert.Equal(0, gate.HeldBytes);
            using (var admitted = await client.PostAsJsonAsync($"/api/conversations/{conversation.Id}/turns",
                new { content = "", requestId = "gate", attachmentIds = new[] { attachment.GetProperty("id").GetGuid() } }, Token))
                Assert.Equal(HttpStatusCode.Accepted, admitted.StatusCode);

            // A full queue answers at once, so the test need not sit through the wait.
            var filled = new MediaMemoryGate(1, maximumWaiters: 0);
            await using var busy = new DatabaseApplicationFactory(connectionString, owner, workspace, services => services.AddSingleton(filled));
            using var busyClient = busy.CreateClient();
            using var lease = await filled.AcquireAsync(1, Long, Token);
            using var refused = await busyClient.PostAsync(uri, Body(), Token);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, refused.StatusCode);
            Assert.Equal("15", refused.Headers.RetryAfter?.Delta?.TotalSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture));
            var refusal = await refused.Content.ReadFromJsonAsync<JsonElement>(Token);
            Assert.Equal("media_busy", refusal.GetProperty("code").GetString());
            Assert.True(refusal.GetProperty("retryable").GetBoolean());
            using var list = await busyClient.GetAsync(uri, Token);
            Assert.Equal(0, (await list.Content.ReadFromJsonAsync<JsonElement>(Token)).GetArrayLength());

            using var refusedDownload = await busyClient.GetAsync($"/api/attachments/{attachment.GetProperty("id").GetGuid()}/content", Token);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, refusedDownload.StatusCode);
            Assert.Equal("media_busy", (await refusedDownload.Content.ReadFromJsonAsync<JsonElement>(Token)).GetProperty("code").GetString());

            lease!.Dispose();
            using var served = await busyClient.GetAsync($"/api/attachments/{attachment.GetProperty("id").GetGuid()}/content", Token);
            Assert.Equal(HttpStatusCode.OK, served.StatusCode);
            Assert.Equal("gate", await served.Content.ReadAsStringAsync(Token));
            Assert.Equal(0, filled.HeldBytes);
        }
        finally
        {
            // Its admitted turn is interrupted when these hosts stop, which leaves a due wake. Left in the shared
            // database, that wake fails every later test that asks for the next due wake, in later runs too.
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
            Directory.Delete(workspace, recursive: true);
        }
    }

    // A request waiting its turn holds no database transaction: the size is read in a scope closed before the wait, so 32
    // waiters do not hold 32 pooled connections idle in a transaction for up to 15 seconds each.
    [PostgreSqlFact]
    public async Task ADownloadWaitingForMemoryHoldsNoTransaction()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var owner = await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(connectionString, $"media-wait-{Guid.NewGuid():N}", "Media Wait"));
        var workspace = Directory.CreateTempSubdirectory("harness-media-wait-").FullName;
        var application = $"media-wait-{Guid.NewGuid():N}";
        try
        {
            var time = new WaitObservingTime();
            var gate = new MediaMemoryGate(1, maximumWaiters: 4, time);
            await using var factory = new DatabaseApplicationFactory($"{connectionString};Application Name={application}", owner, workspace,
                services => services.AddSingleton(gate));
            using var client = factory.CreateClient();
            var conversation = await PostgresTestSupport.CreateConversation(client);
            using var body = new MultipartFormDataContent();
            var file = new ByteArrayContent("wait"u8.ToArray());
            file.Headers.ContentType = new("text/plain");
            body.Add(file, "file", "notes.txt");
            using var uploaded = await client.PostAsync($"/api/conversations/{conversation.Id}/attachments", body, Token);
            var attachment = (await uploaded.Content.ReadFromJsonAsync<JsonElement>(Token)).GetProperty("id").GetGuid();
            using (var admitted = await client.PostAsJsonAsync($"/api/conversations/{conversation.Id}/turns",
                new { content = "", requestId = "wait", attachmentIds = new[] { attachment } }, Token))
                Assert.Equal(HttpStatusCode.Accepted, admitted.StatusCode);

            using var lease = await gate.AcquireAsync(1, Long, Token);
            var download = client.GetAsync($"/api/attachments/{attachment}/content", Token);
            await time.Waiting.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
            await using (var connection = new Npgsql.NpgsqlConnection(connectionString))
            {
                await connection.OpenAsync(Token);
                await using var open = new Npgsql.NpgsqlCommand(
                    "SELECT count(*) FROM pg_stat_activity WHERE application_name=@application AND xact_start IS NOT NULL", connection);
                open.Parameters.AddWithValue("application", application);
                Assert.Equal(0L, await open.ExecuteScalarAsync(Token));
            }
            lease!.Dispose();
            using var served = await download;
            Assert.Equal(HttpStatusCode.OK, served.StatusCode);
            Assert.Equal("wait", await served.Content.ReadAsStringAsync(Token));
        }
        finally
        {
            await PostgresTestSupport.DeleteUsers(connectionString, owner.Id);
            Directory.Delete(workspace, recursive: true);
        }
    }

    /// <summary>The system clock, telling the test when a wait starts: the gate's bounded wait is the only timer here.</summary>
    private sealed class WaitObservingTime : TimeProvider
    {
        internal TaskCompletionSource Waiting { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Waiting.TrySetResult();
            return System.CreateTimer(callback, state, dueTime, period);
        }
    }

    private static RunWorker.RunClaim Claim() => new(Guid.NewGuid(), TestWorkspaces.Owner, Guid.NewGuid(), Guid.NewGuid(), "Local", ProviderTypes.LlamaCpp,
        null, "model", null, TimeSpan.FromSeconds(30));
}
