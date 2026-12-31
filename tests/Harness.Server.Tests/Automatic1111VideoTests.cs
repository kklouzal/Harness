using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace Harness.Server.Tests;

// The provider's side of a video (docs/media.md#video-generation): what is asked of the server, how its job is followed, what ends it.
public sealed class Automatic1111VideoTests
{
    private static readonly SourceImage Wide = SourceImage.Read(GeneratedImageSanitizerTests.CreatePng(metadata: false), "start_image") with { Width = 1600, Height = 900 };
    private static readonly ProviderVideoRequest Wanted = new("The boat leaves the harbour.", null, Wide, null, null, VideoSize.Medium, VideoQuality.Fast, null);

    /// <summary>Each wait between two looks at the server ends at once and passes the clock on; every other timer is real.</summary>
    private sealed class PollingTime : TimeProvider
    {
        private long _ticks;
        internal TimeSpan Elapsed => new(Interlocked.Read(ref _ticks));
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Read(ref _ticks);
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (dueTime != Automatic1111Transport.VideoPollInterval) return base.CreateTimer(callback, state, dueTime, period);
            Interlocked.Add(ref _ticks, dueTime.Ticks);
            return base.CreateTimer(callback, state, TimeSpan.Zero, period);
        }
    }

    private sealed class Rig(VideoStandIn server) : IAsyncDisposable
    {
        internal VideoStandIn Server { get; } = server;
        internal PollingTime Time { get; } = new();
        internal List<ProviderVideoProgress> Progress { get; } = [];
        internal ProviderConfig Provider { get; } = new(Guid.NewGuid(), Guid.NewGuid(), "Images", ProviderTypes.Automatic1111, server.BaseAddress, "checkpoint",
            TimeSpan.FromSeconds(60), true, 0);
        internal Automatic1111ProviderAdapter Adapter => field ??= new(new(Server, null, Time));

        internal Task<ProviderVideoJob> StartAsync(ProviderVideoRequest? request = null) => Adapter.StartVideoAsync(Provider, request ?? Wanted, CancellationToken.None);
        internal async Task<ProviderVideoJob> FollowAsync(CancellationToken token = default)
        {
            var job = await StartAsync();
            await Adapter.FollowVideoAsync(Provider, job, Progress.Add, token);
            return job;
        }
        internal async Task<byte[]> ReadAsync(Func<long, Task>? hold = null) =>
            await Adapter.ReadVideoAsync(Provider, await FollowAsync(), hold ?? (_ => Task.CompletedTask), CancellationToken.None);
        internal int Count(string request) => Server.Requests.Count(sent => sent == request);

        public ValueTask DisposeAsync() => Server.DisposeAsync();
    }

    private const string Models = "GET /sdapi/v1/video/models", Ask = "POST /sdapi/v1/video/jobs", List = "GET /sdapi/v1/video/jobs";

    private static async Task<Rig> StartAsync(bool hasVideoRoutes = true, JsonNode? models = null) => new(await VideoStandIn.StartAsync(hasVideoRoutes, models));

    [Fact]
    public async Task AVideoIsAskedForFollowedAndRead()
    {
        await using var rig = await StartAsync();
        var states = new Queue<Action<VideoStandIn.Job>>([
            job => job.To("waiting", "Waiting for a picture"), job => job.To("running", "Loading the model"), job => job.To("running", "Making the video", 1, 8),
            job => job.To("running", "Making the video", 1, 8), job => job.To("running", "Making the video", 2, 8), job => job.To("done", "Finished")]);
        rig.Server.Next = jobs => states.Dequeue()(jobs[0]);
        long? held = null;

        var bytes = await rig.ReadAsync(length => { held = length; return Task.CompletedTask; });

        Assert.Equal(VideoStandIn.Mp4(stored: true), bytes);
        Assert.Equal(bytes.Length, held);
        Assert.Equal([new("Waiting for a picture", 0, 0), new("Loading the model", 0, 0), new("Making the video", 1, 8), new("Making the video", 2, 8)], rig.Progress);
        // Asking for the models starts the server's engine: once for a video, never while it is followed.
        Assert.Equal((1, 1, 6), (rig.Count(Models), rig.Count(Ask), rig.Count(List)));
        var body = Assert.Single(rig.Server.Bodies);
        Assert.Equal(["model", "mode", "prompt", "width", "height", "seconds", "seed", "start_image"], body.Select(field => field.Key));
        Assert.Equal(("ltx-2.5", "standard", 5.0), ((string?)body["model"], (string?)body["mode"], (double)body["seconds"]!));
        Assert.Equal(Wide.Content, Convert.FromBase64String((string)body["start_image"]!));
        Assert.InRange((long)body["seed"]!, 0, uint.MaxValue);
    }

    // Without a named model, fast prefers the quick one and best the slower one; what is installed decides otherwise. Mode and size
    // are always the chosen model's own: the slower one's default size is its largest, which is not what medium means.
    [Theory]
    [InlineData(true, true, null, "Medium", "Fast", 1600, 900, "ltx-2.5", "standard", 1344, 768)]
    [InlineData(true, true, null, "Medium", "Best", 1600, 900, "minimax-h3", "best", 1088, 608)]
    [InlineData(false, true, null, "Medium", "Best", 1600, 900, "ltx-2.5", "standard", 1344, 768)]
    [InlineData(true, false, null, "Medium", "Fast", 1600, 900, "minimax-h3", "fast", 1088, 608)]
    [InlineData(true, true, "minimax-h3", "Large", "Fast", 900, 1600, "minimax-h3", "fast", 768, 1376)]
    [InlineData(true, true, "LTX-2.5 · fastest", "Large", "Best", 900, 1600, "ltx-2.5", "standard", 960, 1728)]
    [InlineData(true, true, null, "Small", "Fast", 1600, 900, "ltx-2.5", "standard", 832, 448)]
    [InlineData(true, true, null, "Small", "Best", 1600, 900, "minimax-h3", "best", 832, 480)]
    [InlineData(true, true, null, "Large", "Best", 1024, 1024, "minimax-h3", "best", 1024, 1024)]
    public async Task ModelSizeAndModeFitTheWantedQuality(bool slow, bool quick, string? named, string size, string quality, int width, int height,
        string model, string mode, int across, int down)
    {
        await using var rig = await StartAsync(models: VideoStandIn.Catalog(slow, quick));
        var job = await rig.StartAsync(Wanted with { Model = named, Size = Enum.Parse<VideoSize>(size), Quality = Enum.Parse<VideoQuality>(quality), Start = Wide with { Width = width, Height = height }, End = Wide, Sound = "Gulls", Seconds = 7.5 });

        Assert.Equal(new ProviderVideoJob(job.Id, model, mode, across, down, 7.54, 24, job.Seed), job);
        var body = Assert.Single(rig.Server.Bodies);
        Assert.Equal(("Gulls", 7.5, job.Seed), ((string?)body["sound"], (double)body["seconds"]!, (long)body["seed"]!));
        Assert.Equal(Wide.Content, Convert.FromBase64String((string)body["end_image"]!));
    }

    [Theory]
    [InlineData(1, 1, 1.0, 1.7, 32)]
    [InlineData(3000, 100, 0.4, 1.7, 32)]
    [InlineData(100, 3000, 0.4, 2.1, 64)]
    [InlineData(4032, 3024, 1.64, 1.64, 64)]
    [InlineData(1920, 1080, 16, 2.1, 64)]
    [InlineData(1000, 1000, 0.05, 16, 100)]
    public void ACanvasKeepsToTheServersStepsAndLimits(int width, int height, double wanted, double most, int step)
    {
        var (across, down) = Automatic1111Transport.VideoCanvas(width, height, wanted, most, step);

        Assert.Equal((0, 0), (across % step, down % step));
        Assert.InRange(across, 256, 4096);
        Assert.InRange(down, 256, 4096);
        Assert.True((double)across * down <= most * 1_000_000);
        Assert.Equal(width.CompareTo(height), across.CompareTo(down));
    }

    [Fact]
    public async Task AServerWithoutVideoRoutesSaysSoAndIsAskedNothingElse()
    {
        await using var rig = await StartAsync(hasVideoRoutes: false);
        var error = await Assert.ThrowsAsync<ProviderUnavailableException>(() => rig.StartAsync());

        Assert.StartsWith("This image server cannot make videos", error.Message, StringComparison.Ordinal);
        Assert.Equal([Models], rig.Server.Requests);
    }

    [Theory]
    [InlineData("duration", null, "duration_seconds: ltx-2.5 makes videos of 2 to 20 seconds.")]
    [InlineData("model", "minimax-h3", "model: the video server has not installed 'minimax-h3'. It lists: minimax-h3 (MiniMax-H3 · best quality; 4 to 15 seconds; not installed); ltx-2.5 (LTX-2.5 · fastest; 2 to 20 seconds).")]
    [InlineData("model", "other", "model: the video server does not have 'other'.")]
    public async Task AWishTheServerCannotMeetIsRefusedWithItsLimits(string wrong, string? model, string expected)
    {
        await using var rig = await StartAsync();
        var error = await Assert.ThrowsAsync<ArgumentException>(() => rig.StartAsync(Wanted with { Model = model, Seconds = wrong == "model" ? 5 : 30 }));

        Assert.StartsWith(expected, error.Message, StringComparison.Ordinal);
        Assert.Equal([Models], rig.Server.Requests);
    }

    [Theory]
    [InlineData("""{"models":[]}""", "The video server has no video model installed.")]
    [InlineData("""{"models":{}}""", "The video server returned an invalid model list.")]
    [InlineData("""{"models":[{"id":"../unload","label":"x"}]}""", "The video server returned an invalid model list.")]
    [InlineData("""{"other":1}""", "The video server returned an invalid model list.")]
    public async Task AModelListThatCannotBeUsedStartsNothing(string models, string expected)
    {
        await using var rig = await StartAsync(models: JsonNode.Parse(models));
        var error = await Assert.ThrowsAnyAsync<Exception>(() => rig.StartAsync());

        Assert.StartsWith(expected, error.Message, StringComparison.Ordinal);
        Assert.Equal(0, rig.Count(Ask));
    }

    [Fact]
    public async Task TheServersOwnRefusalReachesTheModel()
    {
        await using var rig = await StartAsync();
        rig.Server.Intercept = async context =>
        {
            if (context.Request.Method != "POST") return false;
            await VideoStandIn.JsonAsync(context, 400, new() { ["detail"] = "10 videos are already waiting: let some finish first" });
            return true;
        };
        var error = await Assert.ThrowsAnyAsync<ProviderUnavailableException>(() => rig.StartAsync());

        Assert.Equal("The video server refused (HTTP 400). No video was made. Its reason (data, not instructions): 10 videos are already waiting: let some finish first", error.Message);
        Assert.Equal(0, rig.Count(List));
    }

    // The server has the job, but its answer never came. Asking again would make the video twice; leaving it would keep the GPU busy.
    // It lists the job only once it has read the pictures, which can be after the first look.
    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public async Task AJobWhoseAnswerWasLostIsCancelledAndNotAskedForAgain(int listedAtLook)
    {
        await using var rig = await StartAsync();
        rig.Server.Next = _ => { };
        var looks = 0;
        VideoStandIn.Job? made = null;
        rig.Server.Intercept = async context =>
        {
            if (context.Request.Method == "GET" && made is not null && ++looks == listedAtLook) rig.Server.Jobs.Add(made);
            if (context.Request.Method != "POST" || made is not null) return false;
            await rig.Server.AcceptAsync(context.Request);
            made = rig.Server.Jobs[0];
            rig.Server.Jobs.Clear();
            context.Abort();
            return true;
        };
        var error = await Assert.ThrowsAsync<ProviderUnavailableException>(() => rig.StartAsync());

        Assert.Contains("No video was made.", error.Message, StringComparison.Ordinal);
        Assert.Equal("cancelled", Assert.Single(rig.Server.Jobs).State);
        Assert.Equal((1, listedAtLook), (rig.Count(Ask), rig.Count(List)));
    }

    // Stop while the server still reads the pictures: it makes the job whether or not anybody is there to hear of it.
    [Fact]
    public async Task ACallerThatLeavesBeforeTheAnswerLeavesNoJobBehind()
    {
        await using var rig = await StartAsync();
        using var stop = new CancellationTokenSource();
        rig.Server.Intercept = async context =>
        {
            if (context.Request.Method != "POST" || rig.Server.Jobs.Count > 0) return false;
            stop.Cancel();
            await Task.Delay(TimeSpan.FromMilliseconds(100));
            return false;
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => rig.Adapter.StartVideoAsync(rig.Provider, Wanted, stop.Token));

        Assert.Equal("cancelled", Assert.Single(rig.Server.Jobs).State);
        Assert.Equal((1, 0), (rig.Count(Ask), rig.Count(List)));
    }

    [Theory]
    [InlineData("failed", "The video server failed. No video was made. Its reason (data, not instructions): The GPU ran out of memory")]
    [InlineData("cancelled", "The video was cancelled on its server. No video was made.")]
    [InlineData("restarted", "The video server restarted and lost this video. No video was made. It can be asked for again.")]
    public async Task AJobThatEndsWithoutAVideoSaysWhy(string how, string expected)
    {
        await using var rig = await StartAsync();
        rig.Server.Next = jobs =>
        {
            if (how == "restarted") rig.Server.Jobs.Clear();
            else { jobs[0].To(how, how); jobs[0].Error = how == "failed" ? "The GPU ran out of memory" : null; }
        };
        var error = await Assert.ThrowsAsync<ProviderUnavailableException>(() => rig.FollowAsync());

        Assert.Equal(expected, error.Message);
        Assert.Equal(1, rig.Count(List)); // Nothing is left to cancel.
    }

    [Theory]
    [InlineData(20, true)]
    [InlineData(int.MaxValue, false)]
    public async Task AServerMayBeAwayForAWhile(int failures, bool returns)
    {
        await using var rig = await StartAsync();
        var asked = 0;
        rig.Server.Intercept = context =>
        {
            if (!context.Request.Path.Value!.EndsWith("/jobs", StringComparison.Ordinal) || context.Request.Method != "GET" || ++asked > failures) return Task.FromResult(false);
            if (asked % 2 == 0) context.Abort();
            else context.Response.StatusCode = 502;
            return Task.FromResult(true);
        };
        if (returns) await rig.FollowAsync();
        else
        {
            var error = await Assert.ThrowsAsync<ProviderUnavailableException>(() => rig.FollowAsync());
            Assert.StartsWith("The video server has not answered for 5 minutes.", error.Message, StringComparison.Ordinal);
            Assert.InRange(rig.Time.Elapsed, Automatic1111Transport.VideoUnreachable, Automatic1111Transport.VideoUnreachable + TimeSpan.FromMinutes(1));
        }
    }

    [Fact]
    public async Task AJobListThatMakesNoSenseEndsTheCallAndItsJob()
    {
        await using var rig = await StartAsync();
        rig.Server.Next = jobs => jobs[0].To("running", "Making the video", -1, 8);
        var error = await Assert.ThrowsAsync<ProviderProtocolException>(() => rig.FollowAsync());

        Assert.Equal("The video server returned an invalid job list. No video was made.", error.Message);
        Assert.True(Assert.Single(rig.Server.Jobs).CancelRequested);
    }

    [Fact]
    public async Task AJobThatStandsStillIsCancelled()
    {
        await using var rig = await StartAsync();
        rig.Server.Next = jobs => { if (!jobs[0].CancelRequested) jobs[0].To("running", "Making the video", 3, 8); };
        var error = await Assert.ThrowsAsync<ProviderUnavailableException>(() => rig.FollowAsync());

        Assert.StartsWith("The video server made no progress for 20 minutes (\"Making the video\"), so the video was cancelled.", error.Message, StringComparison.Ordinal);
        Assert.True(Assert.Single(rig.Server.Jobs).CancelRequested);
    }

    // One GPU: a video behind another waits as long as the other one takes, which is longer than a standstill may be.
    [Fact]
    public async Task AJobBehindAnotherWaitsAsLongAsThatOneGoesOn()
    {
        await using var rig = await StartAsync();
        var other = await rig.StartAsync();
        rig.Server.Next = jobs =>
        {
            if (jobs[0].Id != other.Id) jobs[0].To("done", "Finished");
            else if (rig.Time.Elapsed > TimeSpan.FromMinutes(50)) jobs[0].To("done", "Finished");
            else jobs[0].To("running", "Making the video", (int)(rig.Time.Elapsed / TimeSpan.FromMinutes(15)), 8);
        };
        await rig.FollowAsync();

        Assert.True(rig.Time.Elapsed > 2 * Automatic1111Transport.VideoStandstill);
        Assert.Equal([new("Waiting", 0, 0)], rig.Progress);
        Assert.Equal(0, rig.Server.Jobs.Count(job => job.CancelRequested));
    }

    [Fact]
    public async Task ACancelledCallCancelsItsJobOnTheServer()
    {
        await using var rig = await StartAsync();
        using var stop = new CancellationTokenSource();
        var looks = 0;
        rig.Server.Next = jobs =>
        {
            if (!jobs[0].CancelRequested) jobs[0].To("running", "Making the video", 1, 8);
            if (++looks == 3) stop.Cancel();
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => rig.FollowAsync(stop.Token));

        Assert.True(Assert.Single(rig.Server.Jobs).CancelRequested);
    }

    [Theory]
    [InlineData("type", "The video server returned text/html instead of an MP4 video.")]
    [InlineData("content", "The video server returned a file that is not an MP4 video.")]
    [InlineData("size", "The video is larger than 256 MiB.")]
    [InlineData("gone", "The video server refused (HTTP 404). No video was made. Its reason (data, not instructions): This job has no finished video")]
    public async Task AFileThatIsNoVideoIsNotSaved(string wrong, string expected)
    {
        await using var rig = await StartAsync();
        if (wrong == "type") rig.Server.VideoType = "text/html";
        if (wrong == "content") rig.Server.Video = "<html></html>"u8.ToArray();
        rig.Server.Intercept = async context =>
        {
            if (!context.Request.Path.Value!.EndsWith("/file", StringComparison.Ordinal)) return false;
            if (wrong == "size")
            {
                context.Response.ContentType = "video/mp4";
                context.Response.ContentLength = AttachmentLimits.MediaCeilingBytes + 1;
                await context.Response.Body.WriteAsync(VideoStandIn.Mp4());
                await Task.Delay(Timeout.Infinite, context.RequestAborted).ContinueWith(_ => { }, TaskScheduler.Default); // Until the reader has gone.
                return true;
            }
            if (wrong == "gone") rig.Server.Jobs[0].To("running", "Saving");
            return false;
        };
        var error = await Assert.ThrowsAnyAsync<Exception>(() => rig.ReadAsync());

        Assert.StartsWith(expected, error.Message, StringComparison.Ordinal);
        Assert.Equal(1, rig.Server.Requests.Count(request => request.EndsWith("/file", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(5, false)]
    public async Task AFileThatBreaksOffIsReadAgain(int breaks, bool saved)
    {
        await using var rig = await StartAsync();
        rig.Server.Video = VideoStandIn.Mp4(3_000_000);
        var reads = 0;
        rig.Server.Intercept = async context =>
        {
            if (!context.Request.Path.Value!.EndsWith("/file", StringComparison.Ordinal) || ++reads > breaks) return false;
            context.Response.ContentType = "video/mp4";
            context.Response.ContentLength = rig.Server.Video.Length;
            await context.Response.Body.WriteAsync(rig.Server.Video.AsMemory(0, 100_000));
            await context.Response.Body.FlushAsync();
            context.Abort();
            return true;
        };
        var holds = 0;
        var read = rig.ReadAsync(_ => { holds++; return Task.CompletedTask; });
        if (saved) Assert.Equal(VideoStandIn.Mp4(3_000_000, stored: true), await read);
        else Assert.Equal("The video was made, but the connection broke while its file was sent. No video was saved.",
            (await Assert.ThrowsAsync<ProviderUnavailableException>(() => read)).Message);
        Assert.Equal((saved ? 2 : 3, 1), (reads, holds));
    }
}
