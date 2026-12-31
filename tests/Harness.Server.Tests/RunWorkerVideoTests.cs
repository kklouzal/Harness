using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace Harness.Server.Tests;

// video_generate as a call of a run (docs/media.md#video-generation), against a stand-in for the video server.
public sealed partial class RunWorkerPostgreSqlTests
{
    /// <summary>One of RunWorkerPostgreSqlTests' groups: a test class of its own, so it runs beside the others with its own schema.</summary>
    public sealed class VideoPostgreSqlCases
    {
        private static object VideoCall(bool background = false, bool yields = false) => FunctionCall(0, "video", VideoGenerateTool.Name,
            new { start_image = "boat.png", prompt = "The boat leaves the harbour.", background, @yield = yields });

        private static async Task<BackgroundRig> StartAsync(VideoStandIn server)
        {
            var rig = await BackgroundRig.StartAsync(videos: server);
            await File.WriteAllBytesAsync(rig.Moves.PathOf("boat.png"), GeneratedImageSanitizerTests.CreatePng(metadata: false));
            return rig;
        }

        private static JsonNode ResultOf(string text) => JsonNode.Parse(text[text.IndexOf('{')..(text.LastIndexOf('}') + 1)])!;

        [PostgreSqlFact]
        public async Task AVideoIsSavedAttachedAndReportsItsProgress()
        {
            await using var server = await VideoStandIn.StartAsync();
            await using var rig = await StartAsync(server);
            var looks = 0;
            server.Next = jobs => { if (looks++ == 0) jobs[0].To("running", "Making the video", 3, 8); else jobs[0].To("done", "Finished"); };
            Assert.True(rig.Broadcaster.Start(rig.Fixture.UserId, rig.Fixture.ConversationId, rig.Fixture.RunId));
            using var watching = rig.Broadcaster.Subscribe(rig.Fixture.UserId, rig.Fixture.ConversationId)!;

            var run = await rig.TurnAsync(Call(VideoCall()), Say("Here it is."));

            var call = Assert.Single(await ReadToolExecutions(rig.Fixture.ConnectionString, run));
            Assert.Equal("succeeded", call.Status);
            var result = ResultOf(RequestMessages(rig.Requests[^1])[^1].GetProperty("content").GetString()!);
            Assert.Equal(("video", "video/mp4", (long)server.Video.Length), ((string?)result["kind"], (string?)result["media_type"], (long)result["byte_length"]!));
            var made = result["generation"]!;
            Assert.Equal(("quick-two", "standard", 5.04, (long)server.Bodies[0]["seed"]!), ((string?)made["model"], (string?)made["quality"], (double)made["duration_seconds"]!, (long)made["seed"]!));
            Assert.Equal(VideoStandIn.Mp4(stored: true), await File.ReadAllBytesAsync(rig.Moves.PathOf((string)result["workspace_path"]!)));
            Assert.Equal([(run, 1)], await rig.AttachedAsync());

            Assert.True(watching.ToolProgress.TryRead(out var progress));
            Assert.Equal((3d, 8d, "Making the video"), (progress.Progress, progress.Total, progress.Message));

            var configuration = PostgresTestSupport.Configuration(rig.Fixture.ConnectionString, "unused", "unused");
            var preview = await AttachmentEndpoints.PreviewGeneratedVideoAsync(progress.ToolExecutionId, new DefaultHttpContext().Response, configuration,
                new CurrentIdentity(new CurrentUser(rig.Fixture.UserId, "Owner")), new MediaMemoryGate(), CancellationToken.None);
            var file = Assert.IsType<Microsoft.AspNetCore.Http.HttpResults.FileContentHttpResult>(preview);
            Assert.Equal(("video/mp4", server.Video.Length, true), (file.ContentType, file.FileContents.Length, file.EnableRangeProcessing));
        }

        [PostgreSqlFact]
        public async Task AVideoInTheBackgroundWakesTheTurnThatShowsIt()
        {
            await using var server = await VideoStandIn.StartAsync();
            await using var rig = await StartAsync(server);
            var ready = false;
            server.Next = jobs => jobs[0].To(Volatile.Read(ref ready) ? "done" : "running", "Making the video", 1, 8);

            var first = await rig.TurnAsync(Call(VideoCall(background: true, yields: true)));
            Assert.Equal("Paused until a video is ready. Harness will wake this conversation then.", await rig.ReplyAsync(first));
            Volatile.Write(ref ready, true);
            await rig.FinishAsync();
            Assert.True(await rig.WakeAsync());
            var second = await rig.TurnAsync(Say("Here it is."));

            Assert.Equal([(second, 1)], await rig.AttachedAsync());
            Assert.Contains("\"media_type\":\"video/mp4\"", AssertExtends(rig.Requests[0], rig.Requests[1])[^1].GetProperty("content").GetString(), StringComparison.Ordinal);
        }

        [PostgreSqlFact]
        public async Task CancellingTheJobCancelsTheVideoOnItsServer()
        {
            await using var server = await VideoStandIn.StartAsync();
            await using var rig = await StartAsync(server);
            server.Next = jobs => { if (!jobs[0].CancelRequested) jobs[0].To("running", "Making the video", 1, 8); };
            await rig.TurnAsync(Call(VideoCall(background: true)), Say("It is being made."));
            await TestWait.UntilAsync(() => server.Requests.Contains("GET /sdapi/v1/video/jobs"));

            var job = Assert.Single(await rig.JobIdsAsync());
            rig.Moves.Cancellations.Cancel(job);
            await rig.Moves.SettledAsync(job);

            Assert.True(Assert.Single(server.Jobs).CancelRequested);
            Assert.Empty(await rig.AttachedAsync());
        }
    }
}
