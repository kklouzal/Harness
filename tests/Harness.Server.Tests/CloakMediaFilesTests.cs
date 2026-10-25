using System.Security.Cryptography;
using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace Harness.Server.Tests;

public sealed class CloakMediaFilesTests
{
    private static readonly byte[] Png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+jA1sAAAAASUVORK5CYII=");

    [Fact]
    public void CapturePreparationReportsPrimaryAndSnapshotCleanupFailureTogether()
    {
        var primary = new IOException("Decoder could not process the captured video.");
        var cleanup = new UnauthorizedAccessException("FOREIGN_CLEANUP_DIAGNOSTIC credentials-must-not-escape");
        primary.Data["VideoSnapshotCleanupFailure"] = cleanup;
        var receipt = JsonSerializer.SerializeToElement(CloakToolService.PreparationFailure("captures/video.mp4", primary));
        Assert.Equal("IOException", receipt.GetProperty("error_type").GetString());
        Assert.Equal(primary.Message, receipt.GetProperty("error").GetString());
        Assert.Equal("UnauthorizedAccessException", receipt.GetProperty("cleanup_error_type").GetString());
        Assert.Contains("filesystem permissions", receipt.GetProperty("cleanup_error").GetString(), StringComparison.Ordinal);
        Assert.DoesNotContain("FOREIGN_CLEANUP_DIAGNOSTIC", receipt.GetRawText(), StringComparison.Ordinal);
        Assert.Same(cleanup, primary.Data["VideoSnapshotCleanupFailure"]);
        Assert.True(receipt.GetProperty("captured_file_retained").GetBoolean());
    }

    [Fact]
    public void SharedMediaFailureDescriptionBoundsTextAndPreservesCancellationAndOriginalCauses()
    {
        using var lifetime = new CancellationTokenSource();
        lifetime.Cancel();
        var inner = new IOException("FOREIGN_DECODER_STDERR credentials-must-not-escape");
        var primary = new OperationCanceledException(new string('界', 1_000) + "\0\ud800", inner, lifetime.Token);
        var cleanup = new IOException("FOREIGN_CLEANUP_DIAGNOSTIC credentials-must-not-escape");
        primary.Data["VideoSnapshotCleanupFailure"] = cleanup;

        var description = MediaPreparationFailure.WithCleanup(primary, primary.Message);
        var receipt = JsonSerializer.SerializeToElement(CloakToolService.PreparationFailure("captures/video.mp4", primary));

        Assert.InRange(description.Length, 1, ExecTool.MaxErrorLength);
        Assert.True(TextBounds.IsPersistable(description));
        Assert.Contains("Snapshot cleanup also failed (IOException)", description, StringComparison.Ordinal);
        Assert.DoesNotContain("FOREIGN_", description, StringComparison.Ordinal);
        Assert.DoesNotContain("FOREIGN_", receipt.GetRawText(), StringComparison.Ordinal);
        Assert.InRange(receipt.GetProperty("error").GetString()!.Length, 1, 500);
        Assert.Same(inner, primary.InnerException);
        Assert.Same(cleanup, primary.Data["VideoSnapshotCleanupFailure"]);
        Assert.Equal(lifetime.Token, primary.CancellationToken);
    }

    internal static byte[] Wave(int seconds)
    {
        var bytes = WaveAudioValidationTests.Wave(channels: 2);
        Array.Resize(ref bytes, 44 + seconds * 48_000 * 4);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4), (uint)bytes.Length - 8);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(24), 48_000);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(28), 192_000);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(40), (uint)bytes.Length - 44);
        return bytes;
    }

    [Fact]
    public async Task RawCapturePreservesStereoPcmAndRejectsNativeFormatOrCountDrift()
    {
        var root = Directory.CreateTempSubdirectory("harness-cloak-capture-wave-").FullName;
        Directory.CreateDirectory(Path.Combine(root, "captures"));
        var operation = Guid.NewGuid();
        var arguments = new CloakToolArguments(Mode: "audio", DurationSeconds: 1);
        var path = Assert.Single(CloakMediaFiles.ExpectedPaths(root, operation, arguments));
        var bytes = Wave(1);
        JsonElement Receipt(int samples) => JsonSerializer.SerializeToElement(new
        {
            files = new[] { new { path, mediaType = "audio/wav", byteLength = bytes.Length,
                sha256 = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant() } },
            audio = new { samples }
        });
        try
        {
            await File.WriteAllBytesAsync(path, bytes);
            var captured = Assert.Single(await CloakMediaFiles.ReadAsync(root, operation, arguments, Receipt(48_000), CancellationToken.None));
            Assert.Equal(bytes, captured.Bytes);
            await Assert.ThrowsAsync<ChannelProtocolException>(() => CloakMediaFiles.ReadAsync(root, operation, arguments, Receipt(47_999), CancellationToken.None));
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(24), 16_000);
            await File.WriteAllBytesAsync(path, bytes);
            await Assert.ThrowsAsync<ChannelProtocolException>(() => CloakMediaFiles.ReadAsync(root, operation, arguments, Receipt(48_000), CancellationToken.None));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void CaptureMetadataPreservesBoundedVideoAndConcurrentAudioWithoutPrivateFilePaths()
    {
        var metadata = CloakMediaFiles.ParseCaptureMetadata(VideoAndAudioMetadata(),
            new(Mode: "video", DurationSeconds: 3, AudioPublicationId: "same-user-audio"));
        Assert.Equal("2026-10-22T00:00:00.000Z", metadata.GetProperty("startedAt").GetString());
        Assert.Equal(90, metadata.GetProperty("video").GetProperty("outputFrames").GetInt32());
        Assert.Equal("9223372036854775807", metadata.GetProperty("video").GetProperty("sourceTimestampsUs")[0].GetString());
        Assert.Equal("-9223372036854775808", metadata.GetProperty("video").GetProperty("sourceTimestampsUs")[1].GetString());
        Assert.Equal("2026-10-22T00:00:00.125Z", metadata.GetProperty("video").GetProperty("firstFrameAt").GetString());
        Assert.Equal(2999.25, metadata.GetProperty("video").GetProperty("samplingElapsedMilliseconds").GetDouble());
        Assert.Equal(143_040, metadata.GetProperty("audio").GetProperty("samples").GetInt32());
        Assert.Equal(48_000, metadata.GetProperty("audio").GetProperty("sampleRate").GetInt32());
        Assert.Equal(2, metadata.GetProperty("audio").GetProperty("channels").GetInt32());
        Assert.Equal(143_040, metadata.GetProperty("audio").GetProperty("capturedSamples").GetInt32());
        Assert.True(metadata.GetProperty("video").GetProperty("audioMuxed").GetBoolean());
        Assert.Equal("receiver_monotonic", metadata.GetProperty("captureWindow").GetProperty("clock").GetString());
        Assert.Contains("received", metadata.GetProperty("audio").GetProperty("continuity").GetString());
        Assert.False(metadata.TryGetProperty("files", out _));
        Assert.False(metadata.TryGetProperty("userId", out _));
        Assert.DoesNotContain("private-native-path", metadata.GetRawText());
    }

    [Fact]
    public void CaptureMetadataKeepsWallClockObservationsSeparateFromMonotonicMediaDuration()
    {
        var value = JsonNode.Parse(VideoAndAudioMetadata().GetRawText())!;
        value["completedAt"] = "2026-10-21T23:59:59.000Z";
        var metadata = CloakMediaFiles.ParseCaptureMetadata(JsonSerializer.SerializeToElement(value),
            new(Mode: "video", DurationSeconds: 3, AudioPublicationId: "same-user-audio"));
        Assert.Equal("2026-10-21T23:59:59.000Z", metadata.GetProperty("completedAt").GetString());
        Assert.Equal(3, metadata.GetProperty("video").GetProperty("durationSeconds").GetDouble());
    }

    [Theory]
    [InlineData("clock")]
    [InlineData("duration")]
    [InlineData("dimensions")]
    [InlineData("output_count")]
    [InlineData("timestamp_count")]
    [InlineData("timestamp_overflow")]
    [InlineData("timestamp_number")]
    [InlineData("video_duration")]
    [InlineData("audio_rate")]
    [InlineData("audio_samples")]
    [InlineData("audio_duration")]
    [InlineData("first_frame_clock")]
    [InlineData("sampling_negative")]
    [InlineData("sampling_infinite")]
    [InlineData("sampling_window")]
    [InlineData("capture_clock")]
    [InlineData("capture_duration")]
    [InlineData("audio_publication")]
    [InlineData("audio_channels")]
    [InlineData("audio_copied_samples")]
    [InlineData("audio_zero_samples")]
    [InlineData("audio_offset")]
    [InlineData("audio_window_end")]
    [InlineData("audio_last_offset")]
    [InlineData("audio_continuity")]
    [InlineData("audio_mux")]
    [InlineData("audio_codec")]
    [InlineData("audio_codec_alac")]
    public void CaptureMetadataRejectsMalformedOrInconsistentNativeFacts(string defect)
    {
        var value = JsonNode.Parse(VideoAndAudioMetadata().GetRawText())!;
        switch (defect)
        {
            case "clock": value["startedAt"] = "2026-10-22T00:00:00"; break;
            case "duration": value["requestedDurationSeconds"] = 2; break;
            case "dimensions": value["width"] = 8192; break;
            case "output_count": value["video"]!["outputFrames"] = 901; break;
            case "timestamp_count": value["video"]!["sourceTimestampsUs"]!.AsArray().RemoveAt(0); break;
            case "timestamp_overflow": value["video"]!["sourceTimestampsUs"]![0] = "9223372036854775808"; break;
            case "timestamp_number": value["video"]!["sourceTimestampsUs"]![0] = 123; break;
            case "video_duration": value["video"]!["durationSeconds"] = 3.1; break;
            case "audio_rate": value["audio"]!["sampleRate"] = 16_000; break;
            case "audio_samples": value["audio"]!["samples"] = 144_001; break;
            case "audio_duration": value["audio"]!["durationSeconds"] = 3.5; break;
            case "first_frame_clock": value["video"]!["firstFrameAt"] = "invalid"; break;
            case "sampling_negative": value["video"]!["samplingElapsedMilliseconds"] = -1; break;
            case "sampling_infinite": value["video"]!["samplingElapsedMilliseconds"] = JsonNode.Parse("1e999"); break;
            case "sampling_window": value["video"]!["samplingElapsedMilliseconds"] = 3000; break;
            case "capture_clock": value["captureWindow"]!["clock"] = "wall_clock"; break;
            case "capture_duration": value["captureWindow"]!["durationSeconds"] = 2; break;
            case "audio_publication": value["audio"]!["publicationId"] = "different-publication"; break;
            case "audio_channels": value["audio"]!["channels"] = 1; break;
            case "audio_copied_samples": value["audio"]!["capturedSamples"] = 143_039; break;
            case "audio_zero_samples": value["audio"]!["capturedSamples"] = 0; break;
            case "audio_offset": value["audio"]!["firstAudioOffsetSeconds"] = 3; break;
            case "audio_window_end": value["audio"]!["firstAudioOffsetSeconds"] = 2; break;
            case "audio_last_offset": value["audio"]!["lastAudioOffsetSeconds"] = 3; break;
            case "audio_continuity": value["audio"]!["continuity"] = new string('x', 501); break;
            case "audio_mux": value["video"]!["audioMuxed"] = false; break;
            case "audio_codec": value["video"]!["audioCodec"] = "aac"; break;
            case "audio_codec_alac": value["video"]!["audioCodec"] = "alac"; break;
        }
        Assert.Throws<ChannelProtocolException>(() => CloakMediaFiles.ParseCaptureMetadata(JsonSerializer.SerializeToElement(value),
            new(Mode: "video", DurationSeconds: 3, AudioPublicationId: "same-user-audio")));
    }

    private static JsonElement VideoAndAudioMetadata() => JsonSerializer.SerializeToElement(new
    {
        startedAt = "2026-10-22T00:00:00.000Z",
        completedAt = "2026-10-22T00:00:03.500Z",
        requestedDurationSeconds = 3,
        width = 1920,
        height = 1080,
        userId = "private-user-id",
        captureWindow = new
        {
            clock = "receiver_monotonic",
            durationSeconds = 3,
            startedAt = "2026-10-22T00:00:00.125Z",
            alignment = "best_effort_receiver_clock"
        },
        files = new[] { new { path = "/private-native-path/captures/recording.mp4" } },
        video = new
        {
            outputFrames = 90,
            sampledSourceFrames = 45,
            firstFrameAt = "2026-10-22T00:00:00.125Z",
            samplingElapsedMilliseconds = 2999.25,
            sourceTimestampsUs = Enumerable.Range(0, 90).Select(index => index == 1 ? "-9223372036854775808" : "9223372036854775807").ToArray(),
            framesPerSecond = 30,
            durationSeconds = 3,
            sampling = "Bounded sampling; not every source frame is retained.",
            audioMuxed = true,
            audioCodec = "flac"
        },
        audio = new
        {
            publicationId = "same-user-audio",
            sampleRate = 48_000,
            channels = 2,
            bitsPerSample = 16,
            samples = 143_040,
            capturedSamples = 143_040,
            firstAudioOffsetSeconds = 0.01,
            lastAudioOffsetSeconds = 2.97,
            durationSeconds = (double)143_040 / 48_000,
            synchronization = "best_effort_receiver_clock; source synchronization not guaranteed",
            continuity = "Only received samples are retained; source packet timing and gaps are not known."
        }
    });

    [Fact]
    public async Task CaptureReceiptReadsOnlyExactOperationFileAndChecksHash()
    {
        var root = Directory.CreateTempSubdirectory("harness-cloak-capture-").FullName;
        Directory.CreateDirectory(Path.Combine(root, "captures"));
        var operation = Guid.NewGuid();
        var arguments = new CloakToolArguments(Mode: "image");
        var path = Assert.Single(CloakMediaFiles.ExpectedPaths(root, operation, arguments));
        try
        {
            await File.WriteAllBytesAsync(path, Png);
            var receipt = Receipt(path, Png);
            var file = Assert.Single(await CloakMediaFiles.ReadAsync(root, operation, arguments, receipt, CancellationToken.None));
            Assert.Equal(Png, file.Bytes);
            Assert.Equal("image/png", file.MediaType);
            await Assert.ThrowsAsync<ChannelProtocolException>(() => CloakMediaFiles.ReadAsync(root, Guid.NewGuid(), arguments, receipt, CancellationToken.None));
            await Assert.ThrowsAsync<ChannelProtocolException>(() => CloakMediaFiles.ReadAsync(root, operation, arguments,
                Receipt(path, Png, hash: new string('0', 64)), CancellationToken.None));
            Assert.Equal(Png, await File.ReadAllBytesAsync(path));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task CaptureReceiptRejectsFileAndDirectorySymlinks()
    {
        var root = Directory.CreateTempSubdirectory("harness-cloak-capture-link-").FullName;
        var foreign = Directory.CreateTempSubdirectory("harness-cloak-capture-foreign-").FullName;
        Directory.CreateDirectory(Path.Combine(root, "captures"));
        var operation = Guid.NewGuid();
        var arguments = new CloakToolArguments(Mode: "image");
        var path = Assert.Single(CloakMediaFiles.ExpectedPaths(root, operation, arguments));
        var target = Path.Combine(foreign, Path.GetFileName(path));
        try
        {
            await File.WriteAllBytesAsync(target, Png);
            File.CreateSymbolicLink(path, target);
            await Assert.ThrowsAnyAsync<IOException>(() => CloakMediaFiles.ReadAsync(root, operation, arguments, Receipt(path, Png), CancellationToken.None));
            File.Delete(path);
            Directory.Delete(Path.GetDirectoryName(path)!);
            Directory.CreateSymbolicLink(Path.GetDirectoryName(path)!, foreign);
            await Assert.ThrowsAnyAsync<IOException>(() => CloakMediaFiles.ReadAsync(root, operation, arguments, Receipt(path, Png), CancellationToken.None));
            Assert.ThrowsAny<IOException>(() => CloakMediaFiles.DeleteOwned(root, path));
            Assert.Equal(Png, await File.ReadAllBytesAsync(target));
        }
        finally
        {
            if (new DirectoryInfo(Path.Combine(root, "captures")).LinkTarget is not null) Directory.Delete(Path.Combine(root, "captures"));
            Directory.Delete(root, recursive: true); Directory.Delete(foreign, recursive: true);
        }
    }

    [Fact]
    public void CapturePathsBoundVideoAndAudioToDistinctSameOperationFiles()
    {
        var operation = Guid.NewGuid();
        var files = CloakMediaFiles.ExpectedPaths("/private/account", operation,
            new(Mode: "video", AudioPublicationId: "audio-publication"));
        Assert.Equal(new[] { $"/private/account/captures/{operation:D}.mp4", $"/private/account/captures/{operation:D}.wav" }, files);
    }

    [Fact]
    public void DiscoveryPreservesExactIdentityAndRejectsDuplicateOrUnboundedMetadata()
    {
        var stream = new { userId = "UserExact", publicationId = "PubExact", kind = "video", source = "screen_share", muted = false, subscribed = true };
        var parsed = Assert.Single(CloakMediaFiles.ParseStreams(JsonSerializer.SerializeToElement(new { streams = new[] { stream } })));
        Assert.Equal("UserExact", parsed.UserId);
        Assert.Equal("PubExact", parsed.PublicationId);
        Assert.Throws<ChannelProtocolException>(() => CloakMediaFiles.ParseStreams(JsonSerializer.SerializeToElement(new { streams = new[] { stream, stream } })));
        Assert.Throws<ChannelProtocolException>(() => CloakMediaFiles.ParseStreams(JsonSerializer.SerializeToElement(new { streams = Enumerable.Repeat(stream, 1025) })));
        Assert.Throws<ChannelProtocolException>(() => CloakMediaFiles.ParseStreams(JsonSerializer.SerializeToElement(new
        { streams = new[] { new { userId = "bad\nidentity", publicationId = "p", kind = "video", source = "camera", muted = false, subscribed = true } } })));
    }

    [Fact]
    public void OrphanSweepRejectsUnrecognizedNamesAndDoesNotFollowCaptureDirectoryLinks()
    {
        var root = Directory.CreateTempSubdirectory("harness-cloak-capture-sweep-").FullName;
        var foreign = Directory.CreateTempSubdirectory("harness-cloak-capture-held-").FullName;
        var path = Path.Combine(foreign, $"{Guid.NewGuid():D}.png");
        try
        {
            File.WriteAllBytes(path, Png);
            Directory.CreateSymbolicLink(Path.Combine(root, "captures"), foreign);
            Assert.ThrowsAny<IOException>(() => CloakMediaFiles.SweepOrphans(root));
            Assert.True(File.Exists(path));
            Directory.Delete(Path.Combine(root, "captures"));
            Directory.CreateDirectory(Path.Combine(root, "captures"));
            var unknown = Path.Combine(root, "captures", "foreign.png");
            File.WriteAllBytes(unknown, Png);
            Assert.Throws<ChannelAuthenticationUnavailableException>(() => CloakMediaFiles.SweepOrphans(root));
            Assert.True(File.Exists(unknown));
        }
        finally
        {
            if (new DirectoryInfo(Path.Combine(root, "captures")).LinkTarget is not null) Directory.Delete(Path.Combine(root, "captures"));
            Directory.Delete(root, recursive: true); Directory.Delete(foreign, recursive: true);
        }
    }

    private static JsonElement Receipt(string path, byte[] bytes, string? hash = null) => JsonSerializer.SerializeToElement(new
    {
        files = new[] { new { path, mediaType = "image/png", byteLength = bytes.Length,
            sha256 = hash ?? Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant() } }
    });
}
