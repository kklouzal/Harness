using System.Diagnostics;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Harness.Server.Tests;

public sealed class AudioSourceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"harness-audio-source-tests-{Guid.NewGuid():N}");

    public AudioSourceTests() => Directory.CreateDirectory(Path.Combine(_root, "workspace"));

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string Workspace => Path.Combine(_root, "workspace");

    private static RunWorker.RunClaim Claim() => new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "Local",
        ProviderTypes.LlamaCpp, null, "model", null, TimeSpan.FromSeconds(30));

    private static IConfiguration Configuration(params (string Key, string Value)[] values) => new ConfigurationBuilder()
        .AddInMemoryCollection(values.Select(pair => new KeyValuePair<string, string?>(pair.Key, pair.Value))
            .Append(new("ConnectionStrings:Postgres", "Host=unused"))).Build();

    // A tone of the given length in any container ffmpeg writes (Ogg Opus as generate_audio stores clips, MP4 with a
    // video stream first, as a downloaded video might be).
    private static void Tone(string path, double seconds, params string[] format)
    {
        var start = new ProcessStartInfo("ffmpeg") { RedirectStandardError = true, UseShellExecute = false };
        foreach (var argument in new[] { "-v", "error", "-y", "-f", "lavfi", "-i", $"sine=frequency=440:duration={seconds}" }
            .Concat(format).Append(path))
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        var errors = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, errors);
    }

    private static ProviderAudioGenerationRequest Request(double duration, string source, double? start = null, double? end = null)
    {
        Assert.True(AudioSourceReference.TryParse(source, out var reference, out var error), error);
        return new("Remake", AudioGenerationKind.Music, duration, Source: reference, SectionStart: start, SectionEnd: end);
    }

    [Fact]
    public async Task AWorkspaceClipIsDecodedToTheServersWaveCutToTheClipsLengthAndRemovedWithItsDirectory()
    {
        Directory.CreateDirectory(Path.Combine(Workspace, ".harness/outbox/a"));
        Tone(Path.Combine(Workspace, ".harness/outbox/a/music.ogg"), 8, "-c:a", "libopus", "-b:a", "128k");
        var resolver = new AudioSourceResolver(Configuration());
        string directory;
        using (var resolved = await resolver.ResolveAsync(Claim(), Workspace, Request(5, ".harness/outbox/a/music.ogg"),
            TestContext.Current.CancellationToken))
        {
            Assert.Equal(5, resolved.Seconds, 2);
            var wave = await File.ReadAllBytesAsync(resolved.WavePath, TestContext.Current.CancellationToken);
            // 44.1 kHz stereo 16-bit PCM, a 44-byte header and nothing else.
            Assert.InRange(wave.Length - 44 - 5 * AudioSourceResolver.BytesPerSecond, -4 * 1024, 4 * 1024);
            Assert.Equal(44_100, BitConverter.ToInt32(wave, 24));
            Assert.Equal(2, BitConverter.ToInt16(wave, 22));
            Assert.Equal("file", resolved.Receipt["kind"]);
            Assert.Equal(".harness/outbox/a/music.ogg", resolved.Receipt["reference"]);
            directory = Path.GetDirectoryName(resolved.WavePath)!;
            Assert.Equal(["source.wav"], Directory.GetFiles(directory).Select(Path.GetFileName));
        }
        Assert.False(Directory.Exists(directory));
    }

    [Fact]
    public async Task AVideosAudioIsUsedAndAFileWithoutAudioOrOutsideTheWorkspaceFailsClearly()
    {
        Tone(Path.Combine(Workspace, "clip.mp4"), 3, "-f", "lavfi", "-i", "color=c=blue:s=64x64:d=3", "-map", "1:v", "-map", "0:a",
            "-c:v", "libx264", "-c:a", "aac", "-shortest");
        var resolver = new AudioSourceResolver(Configuration());
        using (var resolved = await resolver.ResolveAsync(Claim(), Workspace, Request(2, "clip.mp4"), TestContext.Current.CancellationToken))
            Assert.Equal(2, resolved.Seconds, 2);
        await File.WriteAllTextAsync(Path.Combine(Workspace, "notes.txt"), "not audio", TestContext.Current.CancellationToken);
        var error = await Assert.ThrowsAsync<AudioSourceException>(() =>
            resolver.ResolveAsync(Claim(), Workspace, Request(2, "notes.txt"), TestContext.Current.CancellationToken));
        Assert.StartsWith("The source has no audio ffmpeg can read", error.Message);
        Assert.EndsWith("No audio was generated.", error.Message);
        await Assert.ThrowsAsync<AudioSourceException>(() =>
            resolver.ResolveAsync(Claim(), Workspace, Request(2, "audio/missing.ogg"), TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<AudioSourceException>(() =>
            resolver.ResolveAsync(Claim(), Workspace, Request(2, "../outside.ogg"), TestContext.Current.CancellationToken));
    }

    [Theory]
    // A variation remakes the whole clip, so the source must be as long.
    [InlineData(10, null, null, 6, "only 6 s long: ask for duration_seconds 6 or less, or keep it and continue it with section_start 6")]
    // A section keeps the source before it and, unless it runs to the clip's end, after it.
    [InlineData(10, 7.0, 10.0, 6, "cannot start at 7 s: use section_start 6 or less")]
    [InlineData(10, 2.0, 5.0, 6, "cannot fill the clip after the section")]
    public void ASourceThatCannotCoverWhatTheClipKeepsIsRefusedWithWhatWouldFit(double duration, double? start, double? end,
        double seconds, string expected)
    {
        var error = Assert.Throws<AudioSourceException>(() => AudioSourceResolver.Fit(Request(duration, "played", start, end), seconds));
        Assert.Contains(expected, error.Message);
    }

    [Theory]
    [InlineData(10, null, null, 9.95)]
    [InlineData(10, 6.0, 10.0, 6)]
    [InlineData(10, 2.0, 5.0, 10)]
    [InlineData(4, 0.0, 4.0, 0.5)]
    public void ASourceThatCoversWhatTheClipKeepsFits(double duration, double? start, double? end, double seconds) =>
        AudioSourceResolver.Fit(Request(duration, "played", start, end), seconds);

    [Fact]
    public async Task ALinkIsFetchedByTheSharedDownloaderProcessAndItsReportIsTrustedOnlyInsideItsDirectory()
    {
        // A stand-in for audio-source.mjs beside the bridge script: it writes a tone where the real one would download.
        var adapter = Path.Combine(_root, "CloakAdapter");
        Directory.CreateDirectory(adapter);
        Tone(Path.Combine(_root, "tone.ogg"), 4, "-c:a", "libopus");
        await File.WriteAllTextAsync(Path.Combine(adapter, "audio-source.mjs"), $$"""
            import { copyFileSync } from 'node:fs'
            const [directory, kind, value] = process.argv.slice(2)
            if (value.includes('fail')) { console.log(JSON.stringify({ error: 'Video unavailable' })); process.exit(1) }
            const path = value.includes('escape') ? '/etc/passwd' : `${directory}/abc.webm`
            if (!value.includes('escape')) copyFileSync({{System.Text.Json.JsonSerializer.Serialize(Path.Combine(_root, "tone.ogg"))}}, path)
            console.log(JSON.stringify({ path, title: `Title of ${kind} ${value}`, duration: 4, videoId: 'dQw4w9WgXcQ' }))
            """, TestContext.Current.CancellationToken);
        var settings = new CloakAdapterSettings(Configuration(("Channels:Cloak:NodeExecutablePath", "node"),
            ("Channels:Cloak:BridgeScriptPath", Path.Combine(adapter, "bridge.mjs"))));
        var resolver = new AudioSourceResolver(Configuration(), settings);
        using (var resolved = await resolver.ResolveAsync(Claim(), Workspace, Request(3, "https://youtu.be/dQw4w9WgXcQ"),
            TestContext.Current.CancellationToken))
        {
            Assert.Equal(3, resolved.Seconds, 2);
            Assert.Equal("link", resolved.Receipt["kind"]);
            Assert.Equal("Title of link https://youtu.be/dQw4w9WgXcQ", resolved.Receipt["title"]);
            Assert.Equal("https://www.youtube.com/watch?v=dQw4w9WgXcQ", resolved.Receipt["url"]);
        }
        var failed = await Assert.ThrowsAsync<AudioSourceException>(() => resolver.ResolveAsync(Claim(), Workspace,
            Request(3, "https://youtu.be/fail"), TestContext.Current.CancellationToken));
        Assert.Equal("The download failed: Video unavailable. No audio was generated.", failed.Message);
        var escaped = await Assert.ThrowsAsync<AudioSourceException>(() => resolver.ResolveAsync(Claim(), Workspace,
            Request(3, "https://youtu.be/escape"), TestContext.Current.CancellationToken));
        Assert.Contains("unexpected file", escaped.Message);
    }
}
