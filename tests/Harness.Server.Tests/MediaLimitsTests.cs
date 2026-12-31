using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Harness.Server.Tests;

// Model-sized media (specification 16.3): the limit calculation per adapter, the attempts and their
// floors, and admission through real ffmpeg. The sandbox is not here: tests/Harness.ExecLauncher.Tests
// covers the launcher root.
public sealed class MediaLimitsTests
{
    private const long MiB = 1024 * 1024;

    [Fact]
    public void TheEffectiveLimitIsTheMinimumOfWhatIsKnownWithinTheCeiling()
    {
        Assert.Equal((25 * MiB, "default"), MediaLimits.Effective(null, null));
        Assert.Equal((10 * MiB, "adapter"), MediaLimits.Effective(10 * MiB, null));
        Assert.Equal((5 * MiB, "override"), MediaLimits.Effective(10 * MiB, 5 * MiB));
        Assert.Equal((10 * MiB, "adapter"), MediaLimits.Effective(10 * MiB, 50 * MiB));
        Assert.Equal((100 * MiB, "override"), MediaLimits.Effective(null, 100 * MiB));
        // An override can raise a local server above the default, never above the ceiling.
        Assert.Equal((119 * MiB, "override"), MediaLimits.Effective(null, 1024 * MiB));
        Assert.Equal((119 * MiB, "adapter"), MediaLimits.Effective(4096 * MiB, null));
    }

    [Fact]
    public void LimitsResolvePerModalityFromTheAdapterAndTheProviderConfiguration()
    {
        var unset = MediaLimits.Resolve("{}", null);
        Assert.Equal((25 * MiB, 25 * MiB, 25 * MiB, "default"), (unset.ImageBytes, unset.VideoBytes, unset.AudioBytes, unset.Source));
        var adapter = MediaLimits.Resolve("{}", new(ImageBytes: 5 * MiB, VideoBytes: 100 * MiB));
        Assert.Equal((5 * MiB, 100 * MiB, 25 * MiB, "adapter"), (adapter.ImageBytes, adapter.VideoBytes, adapter.AudioBytes, adapter.Source));
        Assert.Equal(5 * MiB, adapter.For("image/png"));
        Assert.Equal(100 * MiB, adapter.For("video/mp4"));
        Assert.Equal(25 * MiB, adapter.For("audio/wav"));
        var configured = MediaLimits.Resolve($$"""{"{{MediaLimits.OverrideField}}":{{64 * MiB}}}""", new(ImageBytes: 5 * MiB));
        Assert.Equal((5 * MiB, 64 * MiB, 64 * MiB, "override"), (configured.ImageBytes, configured.VideoBytes, configured.AudioBytes, configured.Source));
    }

    // The sizes are the ones platform.claude.com/docs/en/build-with-claude/vision-coordinates gives for its two tiers.
    [Theory]
    [InlineData(1920, 1080, 1568, 1568, 1456, 819)]
    [InlineData(1075, 1520, 1568, 1568, 924, 1307)]
    [InlineData(2000, 1500, 1568, 1568, 1269, 952)]
    [InlineData(3840, 2160, 2576, 4784, 2576, 1449)]
    [InlineData(100, 40_000, 1568, 1568, 4, 1568)]
    public void TheLargestPictureOfAShapeIsTheOneItsProviderWouldMakeOfIt(int width, int height, int side, int patches, int fittedWidth, int fittedHeight)
    {
        var limits = new ImagePixelLimits(side, 28, patches);
        Assert.False(limits.Fits(width, height));
        Assert.Equal((fittedWidth, fittedHeight), limits.Largest(width, height));
        Assert.True(limits.Fits(fittedWidth, fittedHeight));
    }

    [Fact]
    public void OnlyServersOperatorsConfigureOfferTheOverrideField()
    {
        // The field is part of ConfigurationJson, so a change starts a new continuation.
        var field = OpenAiCompatibleProviderAdapter.ConfigurationFields.Single(item => item.Key == MediaLimits.OverrideField);
        Assert.Equal(ProviderConfigurationFieldType.Integer, field.Type);
        Assert.False(field.Required);
        Assert.Equal((int)MediaLimits.ModelCeilingBytes, field.Maximum);
    }

    [Fact]
    public void AFileAtTheModelCeilingFitsOneJsonStringAndOneMoreMiBDoesNot()
    {
        // Utf8JsonWriter's documented maximum for a string it escapes; the opt-in measurement runs the real writer.
        const long maxJsonCharacters = 166_666_666;
        const int longestPrefix = 64;
        static long Encoded(long bytes) => 4 * ((bytes + 2) / 3) + longestPrefix;
        Assert.True(Encoded(MediaLimits.ModelCeilingBytes) <= maxJsonCharacters);
        Assert.True(Encoded(MediaLimits.ModelCeilingBytes + MiB) > maxJsonCharacters);
        Assert.True(MediaLimits.ModelCeilingBytes < MediaLimits.CeilingBytes);
    }

    [Fact]
    public void WhatCanBeSentFitsTheEncodedAllowanceAtEveryLimit()
    {
        foreach (var limit in new[] { 5 * MiB, 21 * MiB, 25 * MiB, 26 * MiB, 100 * MiB, 119 * MiB })
        {
            var limits = new EffectiveMediaLimits(limit, limit, limit, "override");
            var sendable = limits.SendableBytes("video/mp4");
            Assert.True(sendable <= limit);
            Assert.True(4 * ((sendable + 2) / 3) + 100 <= limits.EncodedBudget, $"{limit}: {sendable} bytes do not fit {limits.EncodedBudget} characters");
        }
        // Below the default's allowance the limit itself is what counts; at the default, the allowance is.
        Assert.Equal(5 * MiB, new EffectiveMediaLimits(5 * MiB, 5 * MiB, 5 * MiB, "override").SendableBytes("image/png"));
        Assert.True(new EffectiveMediaLimits(25 * MiB, 25 * MiB, 25 * MiB, "default").SendableBytes("image/png") < 25 * MiB);
    }

    [Fact]
    public void TheEncodedBudgetKeepsTodaysDefaultAndFitsAFileAtAnyLargerLimit()
    {
        Assert.Equal(HarnessProviderLimits.MaxMediaInputBytes, MediaLimits.EncodedBudget(MediaLimits.DefaultBytes));
        Assert.Equal(HarnessProviderLimits.MaxMediaInputBytes, MediaLimits.EncodedBudget(5 * MiB));
        foreach (var limit in new[] { 26 * MiB, 100 * MiB })
        {
            var budget = MediaLimits.EncodedBudget(limit);
            Assert.True(budget >= 4 * ((limit + 2) / 3) + "data:image/png;base64,".Length, $"{limit} does not fit {budget}.");
            var image = new HarnessImageInput("data:image/png;base64," + new string('A', (int)(4 * ((limit + 2) / 3))));
            new MediaViewBudget(budget).Reserve(new HarnessToolResult("r", true, Image: image));
        }
        Assert.Throws<MediaViewBudgetExceededException>(() => new MediaViewBudget(1024).Reserve(
            new HarnessToolResult("r", true, Image: new HarnessImageInput(new string('A', 2048)))));
    }

    [Fact]
    public void TheRequestBoundFollowsTheBudgetAndStillStopsWhatDoesNotFit()
    {
        List<HarnessMessage> Messages(int encoded) =>
        [
            HarnessMessage.User("Inspect."),
            HarnessMessage.Assistant(null, [new("first", "media_view", "{\"path\":\"a.png\"}")]),
            HarnessMessage.ToolResult("first", "receipt", new HarnessImageInput("data:image/png;base64," + new string('A', encoded)))
        ];
        var forty = Messages(40 * (int)MiB);
        // Over today's wire allowance, under one a larger limit gives: the limit decides, not a constant.
        Assert.Throws<InvalidOperationException>(() => OpenAiCompatibleRequestBuilder.SerializeChatRequest("m", Messages(62 * (int)MiB), true, 64));
        Assert.NotEmpty(OpenAiCompatibleRequestBuilder.SerializeChatRequest("m", forty, true, 64));
        Assert.NotEmpty(OpenAiCompatibleRequestBuilder.SerializeChatRequest("m", Messages(62 * (int)MiB), true, 64, mediaBudget: MediaLimits.EncodedBudget(100 * MiB)));
    }

    [Fact]
    public void ModelMediaIsDecidedByContentAndEverythingElseKeepsTheFileLimit()
    {
        byte[] Sized(byte[] head, long size)
        {
            var bytes = new byte[size];
            head.CopyTo(bytes, 0);
            return bytes;
        }
        byte[] png = [137, 80, 78, 71, 13, 10, 26, 10, 0, 0, 0, 0];
        byte[] pdf = "%PDF-1.7\n\0\0\0"u8.ToArray();
        Assert.True(AttachmentLimits.FitsFileLimit(Sized(png, 100 * MiB)));
        Assert.False(AttachmentLimits.FitsFileLimit(Sized(pdf, 100 * MiB)));
        Assert.True(AttachmentLimits.FitsFileLimit(Sized(pdf, 25 * MiB)));
        Assert.False(AttachmentLimits.FitsFileLimit(Sized(pdf, 25 * MiB + 1)));
        // Above the ceiling, nothing fits.
        Assert.False(AttachmentLimits.FitsFileLimit(Sized(png, AttachmentLimits.MediaCeilingBytes + 1)));
        Assert.Equal(25 * MiB, AttachmentLimits.MaxFileBytes);
        Assert.Equal(256 * MiB, AttachmentLimits.MediaCeilingBytes);
    }

    // Valid sources past the runner's own bounds: a plan it refuses would end every attempt.
    [Fact]
    public void APlanStaysInsideWhatTheRunnerAccepts()
    {
        var job = Guid.NewGuid();
        foreach (var attempt in new[] { 0, 1, 2 })
        {
            var video = MediaCompressionPlan.Next(job, Video(1920, 1080, fps: 1000), "mov", 25 * MiB, attempt, null, 120)!;
            Assert.NotEmpty(MediaCompressionRunner.Arguments(video));
        }
        foreach (var wav in new[] { Wav(2, 768_000), Wav(2, 4_000) })
            Assert.NotEmpty(MediaCompressionRunner.Arguments(MediaCompressionPlan.Next(job, wav, "wav", 25 * MiB, 0, null, 120)!));
    }

    private static MediaFacts Image(int width, int height, long bytes = 50 * MiB) => new(MediaKind.Image, width, height, 0, null, false, 0, 0, bytes);
    private static MediaFacts Video(int width, int height, double seconds = 60, double? fps = 30, long bytes = 50 * MiB) => new(MediaKind.Video, width, height, seconds, fps, false, 0, 0, bytes);
    private static MediaFacts Wav(int channels, int rate, double seconds = 60, long bytes = 50 * MiB) => new(MediaKind.Wav, 0, 0, seconds, null, false, channels, rate, bytes);

    [Fact]
    public void ImageAttemptsReencodeThenDownscaleToTheFloorAndNeverUpscale()
    {
        var job = Guid.NewGuid();
        var source = Image(4000, 3000);
        var first = MediaCompressionPlan.Next(job, source, "png_pipe", 25 * MiB, 0, null, 120)!;
        Assert.Equal((4000, 3000), (first.Width, first.Height));
        var second = MediaCompressionPlan.Next(job, source, "png_pipe", 25 * MiB, 1, 100 * MiB, 120)!;
        Assert.True(second.Width < 4000 && second.Width >= 1024);
        var third = MediaCompressionPlan.Next(job, source, "png_pipe", 25 * MiB, 2, 40 * MiB, 120)!;
        Assert.Equal(1024, third.Width);
        Assert.Equal(768, third.Height);
        Assert.Null(MediaCompressionPlan.Next(job, source, "png_pipe", 25 * MiB, 3, 40 * MiB, 120));
        // A small source keeps its size at every step: the floor is the source's if smaller.
        var small = Image(800, 600);
        foreach (var attempt in new[] { 0, 1, 2 })
        {
            var plan = MediaCompressionPlan.Next(job, small, "png_pipe", MiB, attempt, 10 * MiB, 120)!;
            Assert.Equal((800, 600), (plan.Width, plan.Height));
        }
        // Dimensions over the model limits are fixed from the first attempt.
        var huge = MediaCompressionPlan.Next(job, Image(10000, 10000), "png_pipe", 25 * MiB, 0, null, 120)!;
        Assert.True(huge.Width <= 8192 && (long)huge.Width * huge.Height!.Value <= 16_777_216);
    }

    [Fact]
    public void VideoAttemptsLowerBitrateThenSizeAndRateToTheFloor()
    {
        var job = Guid.NewGuid();
        var source = Video(1920, 1080);
        var first = MediaCompressionPlan.Next(job, source, "mov", 25 * MiB, 0, null, 120)!;
        Assert.Equal((1920, 1080, 30), (first.Width, first.Height, first.FramesPerSecond));
        // The target leaves room for the container: it is under limit/duration.
        Assert.True(first.VideoBitsPerSecond < 8 * 25 * MiB / 60);
        var second = MediaCompressionPlan.Next(job, source, "mov", 25 * MiB, 1, null, 120)!;
        Assert.True(second.VideoBitsPerSecond < first.VideoBitsPerSecond && second.Width < 1920 && second.FramesPerSecond == 15);
        var third = MediaCompressionPlan.Next(job, source, "mov", 25 * MiB, 2, null, 120)!;
        Assert.Equal(480, Math.Min(third.Width!.Value, third.Height!.Value));
        Assert.Equal(5, third.FramesPerSecond);
        Assert.Equal(0, third.Width % 2);
        Assert.Equal(0, third.Height % 2);
        // A source below the floor is not enlarged, and its frame rate is not raised.
        var low = MediaCompressionPlan.Next(job, Video(320, 240, fps: 2), "mov", 25 * MiB, 2, null, 120)!;
        Assert.Equal((320, 240), (low.Width, low.Height));
        Assert.Equal(2, low.FramesPerSecond);
    }

    [Fact]
    public void WavAttemptsDownmixAndResampleToTheFloorThenStop()
    {
        var job = Guid.NewGuid();
        var stereo = Wav(2, 48_000);
        var first = MediaCompressionPlan.Next(job, stereo, "wav", 25 * MiB, 0, null, 120)!;
        Assert.True(first.Mono);
        Assert.Equal(48_000, first.SampleRate);
        var second = MediaCompressionPlan.Next(job, stereo, "wav", 25 * MiB, 1, null, 120)!;
        Assert.Equal(16_000, second.SampleRate);
        Assert.Null(MediaCompressionPlan.Next(job, stereo, "wav", 25 * MiB, 2, null, 120));
        // No attempt repeats the job before it.
        Assert.Equal(16_000, MediaCompressionPlan.Next(job, Wav(1, 48_000), "wav", 25 * MiB, 0, null, 120)!.SampleRate);
        Assert.Null(MediaCompressionPlan.Next(job, Wav(1, 48_000), "wav", 25 * MiB, 1, null, 120));
        Assert.Null(MediaCompressionPlan.Next(job, Wav(2, 16_000), "wav", 25 * MiB, 1, null, 120));
        // Already at the floor: there is nothing it may do.
        Assert.Null(MediaCompressionPlan.Next(job, Wav(1, 16_000), "wav", 25 * MiB, 0, null, 120));
    }

    [Fact]
    public void AnOutputIsUsedOnlyIfItFitsAndMeetsItsFloors()
    {
        var limit = 25 * MiB;
        Assert.Null(MediaCompressionPlan.Unusable(Image(4000, 3000), Image(2000, 1500, 20 * MiB), limit));
        Assert.Contains("still", MediaCompressionPlan.Unusable(Image(4000, 3000), Image(4000, 3000, 26 * MiB), limit));
        Assert.Contains("longest side", MediaCompressionPlan.Unusable(Image(4000, 3000), Image(800, 600, MiB), limit));
        Assert.Null(MediaCompressionPlan.Unusable(Image(800, 600), Image(800, 600, MiB), limit));
        Assert.Contains("upscaled", MediaCompressionPlan.Unusable(Image(800, 600), Image(1600, 1200, MiB), limit));
        Assert.Contains("shape", MediaCompressionPlan.Unusable(Image(4000, 3000), Image(2000, 2000, MiB), limit));

        Assert.Null(MediaCompressionPlan.Unusable(Video(1920, 1080), Video(854, 480, fps: 5, bytes: 20 * MiB), limit));
        Assert.Contains("shortest", MediaCompressionPlan.Unusable(Video(1920, 1080), Video(640, 360, fps: 15, bytes: MiB), limit));
        Assert.Contains("fps", MediaCompressionPlan.Unusable(Video(1920, 1080), Video(854, 480, fps: 2, bytes: MiB), limit));
        Assert.Contains("lost", MediaCompressionPlan.Unusable(Video(1920, 1080, seconds: 60), Video(854, 480, seconds: 30, fps: 5, bytes: MiB), limit));

        Assert.Null(MediaCompressionPlan.Unusable(Wav(2, 48_000), Wav(1, 16_000, bytes: MiB), limit));
        Assert.Contains("mono", MediaCompressionPlan.Unusable(Wav(2, 48_000), Wav(2, 16_000, bytes: MiB), limit));
        Assert.Contains("Hz", MediaCompressionPlan.Unusable(Wav(1, 48_000), Wav(1, 8_000, bytes: MiB), limit));
        Assert.Contains("lost", MediaCompressionPlan.Unusable(Wav(1, 48_000, seconds: 60), Wav(1, 16_000, seconds: 10, bytes: MiB), limit));
    }

    [Fact]
    public void TheSidecarBuildsArgvOnlyFromNumbersAndFixedNames()
    {
        var job = Guid.NewGuid();
        var video = MediaCompressionRunner.Arguments(new(job, "video", "mov", "output.mp4", 30, 854, 480, null, 1_000_000, 15, HasAudio: true));
        Assert.Equal(new[] { "-enable_drefs", "0" }, video.SkipWhile(item => item != "-enable_drefs").Take(2));
        Assert.Equal("file", video[video.ToList().IndexOf("-protocol_whitelist") + 1]);
        Assert.Equal(MediaStorage.InputFile, video[video.ToList().IndexOf("-i") + 1]);
        Assert.Equal("output.mp4", video[^1]);
        Assert.Contains("0:a:0", video);
        Assert.DoesNotContain("0:a:0", MediaCompressionRunner.Arguments(new(job, "video", "mov", "output.mp4", 30, 854, 480, null, 1_000_000, 15)));
        // Anything else is refused, not passed through, so no value can name a path or a protocol.
        Assert.Throws<ArgumentException>(() => MediaCompressionRunner.Arguments(new(job, "video", "http", "output.mp4", 30, 854, 480, null, 1_000_000, 15)));
        Assert.Throws<ArgumentException>(() => MediaCompressionRunner.Arguments(new(job, "video", "mov", "../x.mp4", 30, 854, 480, null, 1_000_000, 15)));
        Assert.Throws<ArgumentException>(() => MediaCompressionRunner.Arguments(new(job, "video", "mov", "output.mp4", 3000, 854, 480, null, 1_000_000, 15)));
        Assert.Throws<ArgumentException>(() => MediaCompressionRunner.Arguments(new(job, "video", "mov", "output.mp4", 30, -1, 480, null, 1_000_000, 15)));
        Assert.Throws<ArgumentException>(() => MediaCompressionRunner.Arguments(new(job, "script", "mov", "output.mp4", 30)));
        Assert.Throws<ArgumentException>(() => MediaCompressionRunner.Arguments(new(Guid.Empty, "wav", "wav", "output.wav", 30, SampleRate: 16_000)));
    }

    // The real codec without the sandbox: this is what the sidecar would run, in a directory like its own.
    private sealed class LocalFfmpegRuntime(string workspaceRoot) : IExecRuntime
    {
        internal int Attempts;
        internal Func<MediaCompressionAttempt, MediaCompressionOutcome?>? Intercept;

        public async Task<MediaCompressionOutcome> CompressMediaAsync(MediaCompressionAttempt attempt, CancellationToken token)
        {
            Attempts++;
            token.ThrowIfCancellationRequested();
            if (Intercept?.Invoke(attempt) is { } scripted) return scripted;
            var start = new ProcessStartInfo("ffmpeg")
            {
                WorkingDirectory = Path.Combine(workspaceRoot, MediaStorage.RootDirectory, MediaStorage.JobsDirectory, attempt.JobId.ToString("D")),
                RedirectStandardError = true,
                UseShellExecute = false
            };
            foreach (var argument in MediaCompressionRunner.Arguments(attempt)) start.ArgumentList.Add(argument);
            using var process = Process.Start(start)!;
            var stderr = await process.StandardError.ReadToEndAsync(token);
            await process.WaitForExitAsync(token);
            return process.ExitCode == 0 ? new(true, null) : new(false, stderr);
        }

        public Task<ExecTool.ExecResult> ExecuteAsync(ExecRootDescriptor root, Guid runId, string command, TimeSpan timeout, Guid executionId, CancellationToken cancellationToken, int maximumOutputBytes = ExecTool.MaxOutputBytes) => throw new NotSupportedException();
        public Task<InteractiveResult> ExecuteInteractiveAsync(ExecRootDescriptor root, Guid runId, ExecInteractiveTool.Arguments arguments, int? activeSessionLimit, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<PlaywrightPageResult> ExecutePlaywrightAsync(Guid agentId, Guid runId, Guid conversationId, PlaywrightPageTool.Arguments arguments, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<InteractiveResult> ReadInteractiveAsync(Guid agentId, Guid runId, Guid sessionId, long offset, int waitSeconds, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IReadOnlyList<InteractiveSessionSummary>> ListInteractiveSessionsAsync(Guid agentId, Guid runId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task CloseInteractiveSessionsAsync(Guid agentId, Guid runId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task CloseAllInteractiveSessionsAsync(CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class Rig : IDisposable
    {
        internal readonly string Managed = Directory.CreateTempSubdirectory("harness-media-test-").FullName;
        internal string Root => Path.Combine(Managed, WorkspaceSettings.UsersDirectory, TestWorkspaces.Owner.ToString("D"));
        internal readonly LocalFfmpegRuntime Runtime;
        internal readonly MediaAdmission Admission;
        internal readonly OwnerWorkFence Fence = new(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Postgres"] = "Host=unused.invalid"
        }).Build());

        internal Rig()
        {
            Runtime = new(Root);
            Admission = new(TestWorkspaces.Create(Managed), new TestOwnerRuntimes(Runtime), new ConfigurationBuilder().Build(), TimeProvider.System, ownerWork: Fence);
        }

        internal string JobsDirectory => Path.Combine(Root, MediaStorage.RootDirectory, MediaStorage.JobsDirectory);

        public void Dispose() => Directory.Delete(Managed, recursive: true);
    }

    private static EffectiveMediaLimits Limits(long bytes) => new(bytes, bytes, bytes, "override");

    private static async Task<byte[]> FfmpegAsync(string extension, params string[] arguments)
    {
        var directory = Directory.CreateTempSubdirectory("harness-media-source-");
        try
        {
            var output = Path.Combine(directory.FullName, "out" + extension);
            var start = new ProcessStartInfo("ffmpeg") { RedirectStandardError = true, UseShellExecute = false };
            foreach (var argument in new[] { "-v", "error", "-y" }.Concat(arguments).Append(output)) start.ArgumentList.Add(argument);
            using var process = Process.Start(start)!;
            var stderr = await process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();
            Assert.True(process.ExitCode == 0, stderr);
            return await File.ReadAllBytesAsync(output);
        }
        finally { directory.Delete(true); }
    }

    private static Task<byte[]> NoisePngAsync(int width, int height) =>
        FfmpegAsync(".png", "-f", "lavfi", "-i", $"nullsrc=s={width}x{height},geq=random(1)*255:128:128", "-frames:v", "1", "-pix_fmt", "rgb24");

    [Fact]
    public async Task AFileWithinTheLimitIsNotTouched()
    {
        using var rig = new Rig();
        var png = await NoisePngAsync(64, 64);
        var result = await rig.Admission.AdmitAsync(new(TestWorkspaces.Owner, "a.png", png, Limits(MiB), true, false, false, null, Guid.NewGuid()), TestContext.Current.CancellationToken);
        Assert.Equal(0, rig.Runtime.Attempts);
        Assert.False(JsonNode.Parse(result.Content)!.AsObject().ContainsKey("compressed"));
        Assert.Equal(png.Length, result.MediaPreview!.Content.Length);
    }

    // Spec 11.3: one compression at a time across the instance, whoever's Pod runs it.
    [Fact]
    public async Task CompressionRunsOneAtATimeAcrossOwners()
    {
        using var rig = new Rig();
        var png = await NoisePngAsync(800, 600);
        var (active, most) = (0, 0);
        rig.Runtime.Intercept = _ =>
        {
            var now = Interlocked.Increment(ref active);
            lock (rig) most = Math.Max(most, now);
            Thread.Sleep(50);
            Interlocked.Decrement(ref active);
            return new(false, "scripted");
        };
        var token = TestContext.Current.CancellationToken;
        Task Admit(Guid owner) => Task.Run(() => rig.Admission.AdmitAsync(new(owner, "shots/big.png", png, Limits(png.Length / 2), true, false, false, null, Guid.NewGuid()), token), token);
        var both = new[] { Admit(TestWorkspaces.Owner), Admit(Guid.NewGuid()) };
        foreach (var admission in both) await Assert.ThrowsAsync<MediaRefusalException>(() => admission);
        Assert.Equal(1, most);
    }

    [Fact]
    public async Task AnImageOverTheLimitIsCompressedWithAnHonestReceiptAndItsCopyIsReused()
    {
        using var rig = new Rig();
        var png = await NoisePngAsync(2000, 1500);
        var original = (byte[])png.Clone();
        var limit = png.Length / 2;
        var token = TestContext.Current.CancellationToken;
        var result = await rig.Admission.AdmitAsync(new(TestWorkspaces.Owner, "shots/big.png", png, Limits(limit), true, false, false, null, Guid.NewGuid()), token);
        var receipt = JsonNode.Parse(result.Content)!.AsObject();
        Assert.True((bool)receipt["compressed"]!);
        var compression = receipt["compression"]!;
        Assert.Equal(png.Length, (long)compression["original_bytes"]!);
        Assert.True((long)compression["sent_bytes"]! <= limit);
        Assert.Equal(2000, (int)compression["original_width"]!);
        Assert.Contains("missing detail", (string)compression["note"]!);
        Assert.NotNull(result.Image);
        Assert.Equal(original, png); // The stored file does not change.
        Assert.Empty(Directory.GetDirectories(rig.JobsDirectory)); // The job's scratch is gone.
        var attempts = rig.Runtime.Attempts;
        var again = await rig.Admission.AdmitAsync(new(TestWorkspaces.Owner, "shots/big.png", png, Limits(limit), true, false, false, null, Guid.NewGuid()), token);
        Assert.Equal(attempts, rig.Runtime.Attempts); // The digest and limit are its key.
        Assert.True((bool)JsonNode.Parse(again.Content)!["compressed"]!);
        // A different limit is a different copy.
        await rig.Admission.AdmitAsync(new(TestWorkspaces.Owner, "shots/big.png", png, Limits(limit - 1000), true, false, false, null, Guid.NewGuid()), token);
        Assert.True(rig.Runtime.Attempts > attempts);
    }

    [Fact]
    public async Task ACopyThatNoLongerVerifiesIsNotUsed()
    {
        using var rig = new Rig();
        var png = await NoisePngAsync(1400, 1000);
        var limit = png.Length / 2;
        var token = TestContext.Current.CancellationToken;
        await rig.Admission.AdmitAsync(new(TestWorkspaces.Owner, "big.png", png, Limits(limit), true, false, false, null, Guid.NewGuid()), token);
        var derived = Directory.GetFiles(Path.Combine(rig.Root, MediaStorage.RootDirectory, MediaStorage.DerivedDirectory)).Single();
        await File.WriteAllBytesAsync(derived, new byte[100], token);
        var attempts = rig.Runtime.Attempts;
        var result = await rig.Admission.AdmitAsync(new(TestWorkspaces.Owner, "big.png", png, Limits(limit), true, false, false, null, Guid.NewGuid()), token);
        Assert.True(rig.Runtime.Attempts > attempts);
        Assert.NotNull(result.Image);
    }

    [Fact]
    public async Task AnImageThatCannotReachItsFloorIsRefusedLoudly()
    {
        using var rig = new Rig();
        var png = await NoisePngAsync(1400, 1000);
        var failure = await Assert.ThrowsAsync<MediaRefusalException>(() => rig.Admission.AdmitAsync(
            new(TestWorkspaces.Owner, "noise.png", png, Limits(4096), true, false, false, null, Guid.NewGuid()), TestContext.Current.CancellationToken));
        Assert.Equal(NodeErrors.MediaUnusableAfterCompression, failure.Code);
        Assert.Equal(MediaCompressionPlan.MaxAttempts, rig.Runtime.Attempts);
        Assert.Contains("noise.png", failure.Message);
        Assert.Contains("4096 bytes", failure.Message);
        Assert.Contains("1024 pixels", failure.Message);
        var receipt = JsonNode.Parse(failure.ToolResult())!;
        Assert.Equal("media_unusable_after_compression", (string)receipt["status"]!);
        Assert.Equal(4096, (long)receipt["limit_bytes"]!);
        Assert.False((bool)receipt["executed"]!);
    }

    [Fact]
    public async Task AJobThatFailsOrThrowsIsTheSameLoudRefusalNotAStoppedRun()
    {
        using var rig = new Rig();
        var png = await NoisePngAsync(1400, 1000);
        var token = TestContext.Current.CancellationToken;
        rig.Runtime.Intercept = _ => new(false, "decoder exploded");
        var failed = await Assert.ThrowsAsync<MediaRefusalException>(() => rig.Admission.AdmitAsync(new(TestWorkspaces.Owner, "x.png", png, Limits(4096), true, false, false, null, Guid.NewGuid()), token));
        Assert.Contains("decoder exploded", failed.Message);
        rig.Runtime.Intercept = _ => throw new HttpRequestException("sidecar away");
        var unsettled = await Assert.ThrowsAsync<MediaRefusalException>(() => rig.Admission.AdmitAsync(new(TestWorkspaces.Owner, "x.png", png, Limits(4096), true, false, false, null, Guid.NewGuid()), token));
        Assert.Equal(NodeErrors.MediaUnusableAfterCompression, unsettled.Code);
        Assert.Contains("sidecar away", unsettled.Message);
        Assert.Empty(Directory.GetDirectories(rig.JobsDirectory));
    }

    // Disabling the account cancels its fence: the refusal says so, not that the compression ran out of time.
    [Fact]
    public async Task ACompressionTheAccountsFenceStopsIsRefusedAsTheAccountsNotAsATimeout()
    {
        using var rig = new Rig();
        var png = await NoisePngAsync(1400, 1000);
        rig.Runtime.Intercept = _ =>
        {
            rig.Fence.Cancel(TestWorkspaces.Owner);
            return new(false, "interrupted");
        };
        var refused = await Assert.ThrowsAsync<MediaRefusalException>(() => rig.Admission.AdmitAsync(
            new(TestWorkspaces.Owner, "x.png", png, Limits(4096), true, false, false, null, Guid.NewGuid()), TestContext.Current.CancellationToken));
        Assert.Equal(NodeErrors.AccountDisabled, refused.Code);
        Assert.DoesNotContain("deadline", refused.Message, StringComparison.Ordinal);
        Assert.Empty(Directory.GetDirectories(rig.JobsDirectory));
    }

    [Fact]
    public async Task AVideoIsCompressedAndNeverTrimmed()
    {
        using var rig = new Rig();
        var mp4 = await FfmpegAsync(".mp4", "-f", "lavfi", "-i", "testsrc2=s=1280x720:r=24:d=6", "-c:v", "libx264", "-preset", "ultrafast", "-qp", "0", "-pix_fmt", "yuv420p");
        var limit = mp4.Length / 3;
        var result = await rig.Admission.AdmitAsync(new(TestWorkspaces.Owner, "clip.mp4", mp4, Limits(limit), false, true, false, null, Guid.NewGuid()), TestContext.Current.CancellationToken);
        var receipt = JsonNode.Parse(result.Content)!.AsObject();
        Assert.True((bool)receipt["compressed"]!);
        Assert.True((long)receipt["compression"]!["sent_bytes"]! <= limit);
        Assert.InRange((double)receipt["duration_seconds"]!, 5.5, 6.5);
        Assert.NotNull(result.Video);
    }

    // As the video server makes them: H.264 with AAC sound, and the whole request in the metadata (docs/media.md#video-generation).
    [Theory]
    [InlineData("0")]
    [InlineData("+faststart")]
    public async Task AGeneratedVideoLosesItsMetadataAndIsShownWithItsSound(string flags)
    {
        const string request = "a secret harbour";
        var made = await FfmpegAsync(".mp4", "-f", "lavfi", "-i", "testsrc2=s=320x192:r=24:d=3", "-f", "lavfi", "-i", "sine=f=440:r=48000:d=3",
            "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p", "-c:a", "aac", "-metadata", $"prompt={request}",
            "-movflags", "use_metadata_tags" + (flags == "0" ? "" : flags));
        var stored = made.ToArray();
        GeneratedVideoSanitizer.ClearMetadata(stored);

        Assert.True(made.AsSpan().IndexOf("a secret harbour"u8) >= 0);
        Assert.Equal((made.Length, -1), (stored.Length, stored.AsSpan().IndexOf("a secret harbour"u8)));
        using var rig = new Rig();
        MediaAdmissionRequest Request(byte[] bytes) => new(TestWorkspaces.Owner, "video.mp4", bytes, Limits(MiB), true, true, true, null, Guid.NewGuid());
        var (before, after) = (await rig.Admission.AdmitAsync(Request(made), TestContext.Current.CancellationToken),
            await rig.Admission.AdmitAsync(Request(stored), TestContext.Current.CancellationToken));
        Assert.NotNull(after.Video);
        Assert.Equal(before.Audio!.Data, after.Audio!.Data); // The same sound: every offset in the file is still right.
        Assert.InRange((double)JsonNode.Parse(after.Content)!["duration_seconds"]!, 2.9, 3.2);
        for (var length = 0; length < stored.Length; length += Math.Max(1, stored.Length / 97))
        {
            // Cut off anywhere, it is refused or still whole boxes; it never reads past its end.
            try { GeneratedVideoSanitizer.ClearMetadata(made.AsSpan(0, length).ToArray()); }
            catch (IOException) { }
        }
    }

    // The lengths of the boxes are the file's own claim: none may lead past the end, back, or nowhere.
    [Theory]
    [InlineData("short size", true)]
    [InlineData("long size", true)]
    [InlineData("long size that leads back", false)]
    [InlineData("long size below its own length", false)]
    [InlineData("long size without room for it", false)]
    [InlineData("size below its own length", false)]
    [InlineData("size past the end", false)]
    [InlineData("open end inside another box", false)]
    [InlineData("no movie", false)]
    public void AVideosBoxesAreReadOnlyWithinTheirBounds(string metadata, bool cleared)
    {
        byte[] secret = [.. "a secret harbour"u8];
        byte[] Box(string type, uint size, params byte[] content)
        {
            var box = new byte[8 + content.Length];
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(box, size);
            System.Text.Encoding.ASCII.GetBytes(type, box.AsSpan(4));
            content.CopyTo(box, 8);
            return box;
        }
        byte[] Long(long size)
        {
            var content = new byte[8 + secret.Length];
            System.Buffers.Binary.BinaryPrimitives.WriteInt64BigEndian(content, size);
            secret.CopyTo(content, 8);
            return Box("udta", 1, content);
        }
        var user = metadata switch
        {
            "long size" => Long(16 + secret.Length),
            "long size that leads back" => Long(-32),
            "long size below its own length" => Long(8),
            "long size without room for it" => Box("udta", 1),
            "size below its own length" => Box("udta", 7, secret),
            "size past the end" => Box("udta", uint.MaxValue, secret),
            "open end inside another box" => Box("udta", 0, secret),
            _ => Box("udta", 8 + (uint)secret.Length, secret)
        };
        // The last box of a file may be open: it goes to the end.
        byte[] file = [.. Box("ftyp", 12, [1, 2, 3, 4]), .. Box(metadata == "no movie" ? "skip" : "moov", 8 + (uint)user.Length, user), .. Box("mdat", 0, 7, 7, 7)];

        if (cleared)
        {
            GeneratedVideoSanitizer.ClearMetadata(file);
            Assert.Equal((-1, 7), (file.AsSpan().IndexOf(secret), file[^1]));
        }
        else Assert.Throws<IOException>(() => GeneratedVideoSanitizer.ClearMetadata(file));
    }

    [Fact]
    public async Task AVideoOverTheDurationLimitIsRefusedWithoutAJob()
    {
        using var rig = new Rig();
        var mp4 = await FfmpegAsync(".mp4", "-f", "lavfi", "-i", "color=c=black:s=64x64:r=1:d=121", "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p");
        var failure = await Assert.ThrowsAsync<MediaRefusalException>(() => rig.Admission.AdmitAsync(
            new(TestWorkspaces.Owner, "long.mp4", mp4, Limits(mp4.Length - 1), false, true, false, null, Guid.NewGuid()), TestContext.Current.CancellationToken));
        Assert.Equal(NodeErrors.MediaUnusableAfterCompression, failure.Code);
        Assert.Contains("never trims", failure.Message);
        Assert.Equal(0, rig.Runtime.Attempts);
    }

    [Fact]
    public async Task AWavIsDownmixedAndResampledWithinItsFloor()
    {
        using var rig = new Rig();
        var wav = await FfmpegAsync(".wav", "-f", "lavfi", "-i", "sine=f=440:r=48000:d=2", "-ac", "2", "-c:a", "pcm_s16le");
        var facts = MediaAdmission.WavFacts(wav);
        Assert.Equal((2, 48_000), (facts.Channels, facts.SampleRate));
        var result = await rig.Admission.AdmitAsync(new(TestWorkspaces.Owner, "a.wav", wav, Limits(wav.Length / 4), false, false, true, null, Guid.NewGuid()), TestContext.Current.CancellationToken);
        Assert.True((bool)JsonNode.Parse(result.Content)!["compressed"]!);
        Assert.NotNull(result.Audio);
        Assert.Contains("16000 Hz, 1-channel", (string)JsonNode.Parse(result.Content)!["processing"]!);
    }

    // generate_audio stores Ogg Opus, and models take sound as WAV.
    [Theory]
    [InlineData("libopus")]
    [InlineData("libvorbis")]
    public async Task OggSoundIsSentDecodedAndItsReceiptSaysSo(string codec)
    {
        using var rig = new Rig();
        var token = TestContext.Current.CancellationToken;
        var ogg = await FfmpegAsync(".ogg", "-f", "lavfi", "-i", "sine=f=440:r=48000:d=3", "-ac", "2", "-c:a", codec);
        MediaAdmissionRequest Request(byte[] bytes, long limit, bool audio = true) =>
            new(TestWorkspaces.Owner, "music.ogg", bytes, Limits(limit), true, true, audio, null, Guid.NewGuid());

        var result = await rig.Admission.AdmitAsync(Request(ogg, MiB), token);
        var sent = Convert.FromBase64String(result.Audio!.Data);
        var facts = MediaAdmission.WavFacts(sent);
        Assert.Equal((2, 48_000), (facts.Channels, facts.SampleRate));
        Assert.InRange(facts.Seconds, 2.95, 3.05);
        Assert.Equal(sent, result.MediaPreview!.Content);
        var receipt = JsonNode.Parse(result.Content)!.AsObject();
        Assert.Equal("audio/ogg", (string)receipt["converted_from"]!);
        Assert.Contains("48000 Hz, 2-channel", (string)receipt["processing"]!);
        Assert.False(receipt.ContainsKey("compressed")); // Nothing was lost.
        await rig.Admission.AdmitAsync(Request(ogg, MiB), token);
        Assert.Equal(1, rig.Runtime.Attempts); // The copy is reused.

        // 576 KB as it is and 288 KB in mono: only the floor's 96 KB fits, and only that is tried.
        var reduced = await rig.Admission.AdmitAsync(Request(ogg, 200_000), token);
        receipt = JsonNode.Parse(reduced.Content)!.AsObject();
        Assert.True((bool)receipt["compressed"]!);
        Assert.Contains("16000 Hz, 1-channel", (string)receipt["processing"]!);
        Assert.Contains("48000 Hz, 2 channels", (string)receipt["processing"]!);
        Assert.Equal(2, rig.Runtime.Attempts);

        // Too long at any setting, no sound input, or not a whole file: nothing runs.
        var refused = await Assert.ThrowsAsync<MediaRefusalException>(() => rig.Admission.AdmitAsync(Request(ogg, 90_000), token));
        Assert.Equal(NodeErrors.MediaUnusableAfterCompression, refused.Code);
        Assert.Contains("View a shorter part", refused.Message);
        refused = await Assert.ThrowsAsync<MediaRefusalException>(() => rig.Admission.AdmitAsync(Request(ogg, MiB, audio: false), token));
        Assert.Equal(NodeErrors.ModelLacksModality, refused.Code);
        refused = await Assert.ThrowsAsync<MediaRefusalException>(() => rig.Admission.AdmitAsync(Request(ogg[..20], MiB), token));
        Assert.Contains("not a complete Ogg file", refused.Message);
        Assert.Equal(2, rig.Runtime.Attempts);
    }

    [Fact]
    public async Task AModelWithNoPathIsRefusedImmediatelyAndNothingRuns()
    {
        using var rig = new Rig();
        var png = await NoisePngAsync(64, 64);
        var failure = await Assert.ThrowsAsync<MediaRefusalException>(() => rig.Admission.AdmitAsync(
            new(TestWorkspaces.Owner, "a.png", png, Limits(1), false, true, true, null, Guid.NewGuid()), TestContext.Current.CancellationToken));
        Assert.Equal(NodeErrors.ModelLacksModality, failure.Code);
        Assert.Equal(0, rig.Runtime.Attempts);
    }

    [Fact]
    public void AViewedFileAboveThePreviewLimitSavesNoPreviewAndSaysSo()
    {
        var content = new byte[MediaLimits.PreviewBytes + 1];
        var result = MediaAdmission.WithPreviewRule(new("""{"status":"visual_input"}""", true, MediaPreview: new(content, "image/png", new byte[32])));
        Assert.Null(result.MediaPreview);
        var receipt = JsonNode.Parse(result.Content)!;
        Assert.False((bool)receipt["preview_saved"]!);
        Assert.Contains("no preview was saved", (string)receipt["retention"]!);
        var small = new HarnessToolResult("{}", true, MediaPreview: new(new byte[10], "image/png", new byte[32]));
        Assert.Same(small, MediaAdmission.WithPreviewRule(small));
    }

    // One account's storage failure is that account's: every other account is swept, device outputs still expire for everyone,
    // and the failure is reported after.
    [PostgreSqlFact]
    [System.Runtime.Versioning.SupportedOSPlatform("linux")]
    public async Task OneAccountsStorageFailureLeavesEveryOtherAccountSweptAndOutputsExpired()
    {
        var connectionString = PostgreSqlFactAttribute.ConnectionString!;
        var configuration = PostgresTestSupport.Configuration(connectionString, $"media-retention-{Guid.NewGuid():N}", "Media Retention");
        var owners = new[]
        {
            await TestDatabase.InitializeAsync(configuration),
            await TestDatabase.InitializeAsync(PostgresTestSupport.Configuration(connectionString, $"media-retention-{Guid.NewGuid():N}", "Media Retention"))
        };
        var root = Directory.CreateTempSubdirectory("harness-media-retention-").FullName;
        var workspaces = TestWorkspaces.Create(root);
        var now = DateTimeOffset.UtcNow;
        var blocked = Path.Combine(workspaces.OwnerRoot(owners[0].Id), MediaStorage.RootDirectory, MediaStorage.DerivedDirectory);
        try
        {
            // Both orders: whichever account the sweep reaches first, the other is still swept.
            Directory.CreateDirectory(blocked);
            var expired = new List<string>();
            foreach (var owner in owners)
            {
                var directory = Path.Combine(workspaces.OwnerRoot(owner.Id), MediaStorage.RootDirectory, MediaStorage.DerivedDirectory);
                Directory.CreateDirectory(directory);
                var copy = Path.Combine(directory, "old.webp");
                System.IO.File.WriteAllText(copy, "old");
                System.IO.File.SetLastWriteTimeUtc(copy, (now - TimeSpan.FromDays(8)).UtcDateTime);
                if (owner != owners[0]) expired.Add(copy);
                await using var connection = new Npgsql.NpgsqlConnection(connectionString);
                await connection.OpenAsync(TestContext.Current.CancellationToken);
                await using var output = new Npgsql.NpgsqlCommand("""
                    INSERT INTO companion_device_outputs (tool_execution_id, owner_user_id, agent_id, conversation_id, created_at)
                    VALUES (gen_random_uuid(), @owner, gen_random_uuid(), gen_random_uuid(), clock_timestamp() - interval '400 days')
                    """, connection);
                output.Parameters.AddWithValue("owner", owner.Id);
                await output.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
            }
            System.IO.File.SetUnixFileMode(blocked, UnixFileMode.None);
            var retention = new MediaRetentionService(configuration, workspaces, new ExecutionRootResolver(workspaces, NoCodingRootSource.Instance),
                new DatabaseInitializationReadiness(), TimeProvider.System, Microsoft.Extensions.Logging.Abstractions.NullLogger<MediaRetentionService>.Instance);

            var failure = await Assert.ThrowsAsync<AggregateException>(() => retention.SweepAsync(TestContext.Current.CancellationToken));
            Assert.IsType<UnauthorizedAccessException>(Assert.Single(failure.InnerExceptions));
            Assert.All(expired, copy => Assert.False(System.IO.File.Exists(copy)));
            await using var verify = new Npgsql.NpgsqlConnection(connectionString);
            await verify.OpenAsync(TestContext.Current.CancellationToken);
            await using var open = new Npgsql.NpgsqlCommand(
                "SELECT count(*) FROM companion_device_outputs WHERE owner_user_id = ANY(@owners) AND expired_at IS NULL", verify);
            open.Parameters.AddWithValue("owners", owners.Select(owner => owner.Id).ToArray());
            Assert.Equal(0L, await open.ExecuteScalarAsync(TestContext.Current.CancellationToken));
        }
        finally
        {
            if (Directory.Exists(blocked)) System.IO.File.SetUnixFileMode(blocked, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            await PostgresTestSupport.DeleteUsers(connectionString, owners.Select(owner => owner.Id).ToArray());
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void RetentionRemovesOldCopiesAndThenTheOldestOverQuota()
    {
        var directory = Directory.CreateTempSubdirectory("harness-derived-");
        try
        {
            var now = new DateTimeOffset(2026, 11, 3, 0, 0, 0, TimeSpan.Zero);
            string File(string name, long bytes, TimeSpan age)
            {
                var path = Path.Combine(directory.FullName, name);
                using (var stream = System.IO.File.Create(path)) stream.SetLength(bytes);
                System.IO.File.SetLastWriteTimeUtc(path, (now - age).UtcDateTime);
                return path;
            }
            var expired = File("expired", 10, TimeSpan.FromDays(8));
            var keptRecent = File("recent", MediaRetentionService.DerivedQuotaBytes / 2, TimeSpan.FromHours(1));
            var oldest = File("oldest", MediaRetentionService.DerivedQuotaBytes, TimeSpan.FromDays(3));
            var middle = File("middle", MediaRetentionService.DerivedQuotaBytes / 2, TimeSpan.FromDays(2));
            MediaRetentionService.SweepDerived(directory.FullName, now);
            Assert.False(System.IO.File.Exists(expired));
            Assert.False(System.IO.File.Exists(oldest));
            Assert.True(System.IO.File.Exists(middle));
            Assert.True(System.IO.File.Exists(keptRecent));
        }
        finally { directory.Delete(true); }
    }
}
