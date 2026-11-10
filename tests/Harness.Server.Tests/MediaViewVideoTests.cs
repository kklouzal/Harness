using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

// Several tests put a fake ffprobe first on PATH, which a media read running meanwhile in another class would run too.
[Collection("Process environment tests")]
public sealed class MediaViewVideoTests
{
    internal static byte[] ClipBytes(string extension) =>
        File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "video-view." + extension));

    [Theory]
    [InlineData("mp4", "video/mp4")]
    [InlineData("webm", "video/x-matroska")]
    public async Task RealProbeSuppliesOriginalNativeBytesWithOnlyReceiptPersistable(string extension, string mediaType)
    {
        var workspace = Directory.CreateTempSubdirectory("harness-video-test-");
        var snapshots = Directory.GetDirectories(Path.GetTempPath(), "harness-video-view-*").Order().ToArray();
        try
        {
            var bytes = ClipBytes(extension);
            var path = "clip." + extension;
            await File.WriteAllBytesAsync(Path.Combine(workspace.FullName, path), bytes);
            var result = await MediaViewTool.ReadAsync(path, workspace.FullName, true, true, CancellationToken.None);
            Assert.True(result.Success);
            Assert.Null(result.Image);
            Assert.Equal($"data:{mediaType};base64,{Convert.ToBase64String(bytes)}", result.Video!.DataUrl);
            Assert.DoesNotContain("base64", JsonSerializer.Serialize(result));
            using var receipt = JsonDocument.Parse(result.Content);
            Assert.Equal("native_video_input", receipt.RootElement.GetProperty("status").GetString());
            Assert.Equal(64, receipt.RootElement.GetProperty("width").GetInt32());
            Assert.Equal(48, receipt.RootElement.GetProperty("height").GetInt32());
            Assert.InRange(receipt.RootElement.GetProperty("duration_seconds").GetDouble(), 0.9, 1.1);
            Assert.Contains("not replayed to the model", receipt.RootElement.GetProperty("retention").GetString());
            Assert.False(receipt.RootElement.TryGetProperty("attachment_id", out _));
            Assert.Equal(bytes, await File.ReadAllBytesAsync(Path.Combine(workspace.FullName, path)));
            Assert.Single(workspace.GetFiles());
        }
        finally { workspace.Delete(true); }
        Assert.Equal(snapshots, Directory.GetDirectories(Path.GetTempPath(), "harness-video-view-*").Order().ToArray());
    }

    // A container's attached cover picture (e.g. an embedded thumbnail) is not video:
    // the primary video stream is chosen and the original bytes are supplied unchanged.
    [Fact]
    public async Task RealProbeIgnoresAnAttachedCoverPicture()
    {
        var workspace = Directory.CreateTempSubdirectory("harness-video-test-");
        try
        {
            var bytes = ClipBytes("cover.mp4");
            await File.WriteAllBytesAsync(Path.Combine(workspace.FullName, "clip.mp4"), bytes);
            var result = await MediaViewTool.ReadAsync("clip.mp4", workspace.FullName, true, true, CancellationToken.None);
            Assert.True(result.Success);
            Assert.Equal($"data:video/mp4;base64,{Convert.ToBase64String(bytes)}", result.Video!.DataUrl);
            using var receipt = JsonDocument.Parse(result.Content);
            Assert.Equal(64, receipt.RootElement.GetProperty("width").GetInt32());
            Assert.Equal(48, receipt.RootElement.GetProperty("height").GetInt32());
        }
        finally { workspace.Delete(true); }
    }

    [Fact]
    public void CoverPicturesAreNotCountedAsVideoStreams()
    {
        static byte[] Metadata(params int[] covers) => JsonSerializer.SerializeToUtf8Bytes(new
        {
            streams = covers.Select(cover => new { width = 64, height = 48, disposition = new { attached_pic = cover } }),
            format = new { duration = "1" }
        });
        Assert.Equal(64, VideoMediaReader.ParseMetadata(Metadata(1, 0, 1)).Width);
        Assert.Contains("cover", Assert.Throws<IOException>(() => VideoMediaReader.ParseMetadata(Metadata(1, 1))).Message);
        Assert.Contains("exactly one", Assert.Throws<IOException>(() => VideoMediaReader.ParseMetadata(Metadata(0, 1, 0))).Message);
    }

    [Theory]
    [InlineData("audio.mp4")]
    [InlineData("multiple.mp4")]
    [InlineData("long.mp4")]
    public async Task RealProbeRejectsAudioOnlyMultipleVideoStreamsAndLongClips(string fixture)
    {
        var workspace = Directory.CreateTempSubdirectory("harness-video-test-");
        try
        {
            await File.WriteAllBytesAsync(Path.Combine(workspace.FullName, "clip"), ClipBytes(fixture));
            await Assert.ThrowsAsync<IOException>(() => MediaViewTool.ReadAsync("clip", workspace.FullName, true, true, CancellationToken.None));
        }
        finally { workspace.Delete(true); }
    }

    [Fact]
    public async Task RejectsEscapesSymlinksOversizedAndMalformedContainersAndHonorsCancellation()
    {
        var workspace = Directory.CreateTempSubdirectory("harness-video-test-");
        var snapshots = Directory.GetDirectories(Path.GetTempPath(), "harness-video-view-*").Order().ToArray();
        try
        {
            await File.WriteAllBytesAsync(Path.Combine(workspace.FullName, "bad.mp4"), [0, 0, 0, 24, 102, 116, 121, 112, 0, 0, 0, 0]);
            await Assert.ThrowsAsync<IOException>(() => MediaViewTool.ReadAsync("bad.mp4", workspace.FullName, true, true, CancellationToken.None));
            await Assert.ThrowsAnyAsync<Exception>(() => MediaViewTool.ReadAsync("../outside.mp4", workspace.FullName, true, true, CancellationToken.None));
            File.CreateSymbolicLink(Path.Combine(workspace.FullName, "link.mp4"), "bad.mp4");
            await Assert.ThrowsAnyAsync<IOException>(() => MediaViewTool.ReadAsync("link.mp4", workspace.FullName, true, true, CancellationToken.None));
            await using (var large = File.Create(Path.Combine(workspace.FullName, "large.mp4")))
            {
                await large.WriteAsync(ClipBytes("mp4").AsMemory(0, 12));
                large.SetLength(MediaViewTool.MaxBytes + 1L);
            }
            var oversized = await Assert.ThrowsAsync<IOException>(() => MediaViewTool.ReadAsync("large.mp4", workspace.FullName, true, true, CancellationToken.None));
            Assert.Contains("byte limit", oversized.Message);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => MediaViewTool.ReadAsync("bad.mp4", workspace.FullName, true, true, new CancellationToken(true)));
        }
        finally { workspace.Delete(true); }
        Assert.Equal(snapshots, Directory.GetDirectories(Path.GetTempPath(), "harness-video-view-*").Order().ToArray());
    }

    [Fact]
    public async Task CancellationTerminatesActiveProbeBeforeSnapshotCleanup()
    {
        // Process substitution is test-only; the suite disables parallelization.
        // A marker proves the child started before cancellation is requested.
        if (!OperatingSystem.IsLinux()) return;
        var workspace = Directory.CreateTempSubdirectory("harness-video-cancel-");
        var oldPath = Environment.GetEnvironmentVariable("PATH");
        var oldMarker = Environment.GetEnvironmentVariable("HARNESS_VIDEO_TEST_MARKER");
        var snapshots = Directory.GetDirectories(Path.GetTempPath(), "harness-video-view-*").Order().ToArray();
        using var cancellation = new CancellationTokenSource();
        Task<HarnessToolResult>? viewing = null;
        try
        {
            var marker = Path.Combine(workspace.FullName, "started");
            var probe = Path.Combine(workspace.FullName, "ffprobe");
            await File.WriteAllTextAsync(probe, "#!/bin/sh\nprintf started > \"$HARNESS_VIDEO_TEST_MARKER\"\nexec /bin/sleep 30\n");
            File.SetUnixFileMode(probe, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            Environment.SetEnvironmentVariable("PATH", workspace.FullName + Path.PathSeparator + oldPath);
            Environment.SetEnvironmentVariable("HARNESS_VIDEO_TEST_MARKER", marker);
            await File.WriteAllBytesAsync(Path.Combine(workspace.FullName, "clip.mp4"), ClipBytes("mp4"));
            viewing = MediaViewTool.ReadAsync("clip.mp4", workspace.FullName, true, true, cancellation.Token);
            using var startup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (!File.Exists(marker)) await Task.Delay(10, startup.Token);
            await cancellation.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => viewing.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(snapshots, Directory.GetDirectories(Path.GetTempPath(), "harness-video-view-*").Order().ToArray());
        }
        finally
        {
            try
            {
                await cancellation.CancelAsync();
                if (viewing is not null)
                {
                    try { await viewing; }
                    catch (OperationCanceledException) { /* Expected cancellation; join before cleanup. */ }
                }
            }
            finally
            {
                Environment.SetEnvironmentVariable("PATH", oldPath);
                Environment.SetEnvironmentVariable("HARNESS_VIDEO_TEST_MARKER", oldMarker);
                workspace.Delete(true);
            }
        }
    }

    [Theory]
    [InlineData("stdout")]
    [InlineData("stderr")]
    [InlineData("deadline")]
    public async Task ProbeBoundsOutputAndDeadlineAndCleansSnapshot(string failure)
    {
        if (!OperatingSystem.IsLinux()) return;
        var workspace = Directory.CreateTempSubdirectory("harness-video-bounds-");
        var oldPath = Environment.GetEnvironmentVariable("PATH");
        var snapshots = Directory.GetDirectories(Path.GetTempPath(), "harness-video-view-*").Order().ToArray();
        using var cancellation = new CancellationTokenSource();
        Task<HarnessToolResult>? viewing = null;
        try
        {
            var command = failure == "deadline" ? "exec /bin/sleep 30"
                : "head -c 16385 /dev/zero" + (failure == "stderr" ? " >&2" : "");
            var probe = Path.Combine(workspace.FullName, "ffprobe");
            await File.WriteAllTextAsync(probe, "#!/bin/sh\n" + command + "\n");
            File.SetUnixFileMode(probe, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            Environment.SetEnvironmentVariable("PATH", workspace.FullName + Path.PathSeparator + oldPath);
            await File.WriteAllBytesAsync(Path.Combine(workspace.FullName, "clip"), ClipBytes("mp4"));
            viewing = MediaViewTool.ReadAsync("clip", workspace.FullName, true, true, cancellation.Token);
            var error = await Assert.ThrowsAsync<IOException>(() => viewing.WaitAsync(TimeSpan.FromSeconds(20)));
            Assert.Contains(failure == "deadline" ? "10-second deadline" : "output exceeded", error.Message);
            Assert.Equal(snapshots, Directory.GetDirectories(Path.GetTempPath(), "harness-video-view-*").Order().ToArray());
        }
        finally
        {
            try
            {
                await cancellation.CancelAsync();
                if (viewing is { IsCompleted: false })
                {
                    try { await viewing; }
                    catch (OperationCanceledException) { /* Join cancellation before cleanup. */ }
                }
            }
            finally
            {
                Environment.SetEnvironmentVariable("PATH", oldPath);
                workspace.Delete(true);
            }
        }
    }

    [Theory]
    [InlineData(0, 48, "1", 0, 1)]
    [InlineData(4097, 48, "1", 0, 1)]
    [InlineData(4000, 4000, "1", 0, 1)]
    [InlineData(64, 48, "121", 0, 1)]
    [InlineData(64, 48, "0", 0, 1)]
    [InlineData(64, 48, "NaN", 0, 1)]
    [InlineData(64, 48, "Infinity", 0, 1)]
    [InlineData(64, 48, "N/A", 0, 1)]
    [InlineData(64, 48, "1", 1, 1)]
    [InlineData(64, 48, "1", 0, 0)]
    [InlineData(64, 48, "1", 0, 2)]
    public void RejectsUnsafeOrNonVideoMetadata(int width, int height, string duration, int cover, int count)
    {
        var metadata = JsonSerializer.SerializeToUtf8Bytes(new
        {
            streams = Enumerable.Range(0, count).Select(_ => new { width, height, disposition = new { attached_pic = cover } }),
            format = new { duration }
        });
        Assert.Throws<IOException>(() => VideoMediaReader.ParseMetadata(metadata));
    }

    [Fact]
    public void MalformedMetadataAndCodexNativeVideoFailExplicitly()
    {
        Assert.Throws<IOException>(() => VideoMediaReader.ParseMetadata("{}"u8.ToArray()));
        Assert.Throws<ProviderProtocolException>(() => CodexAppServerProtocol.DynamicToolCallOutputContentItem.FromResult(
            new("receipt", true, Video: new("data:video/mp4;base64,AAAA"))));
    }
}
