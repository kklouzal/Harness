using System.Globalization;
using System.Text.Json;

/// <summary>Limits an adapter or model reports, in bytes per modality; unset means the provider publishes none.</summary>
internal sealed record ProviderMediaLimits(long? ImageBytes = null, long? VideoBytes = null, long? AudioBytes = null, ImagePixelLimits? ImagePixels = null);

/// <summary>
/// The largest picture that reaches the model as it was sent: no edge over <paramref name="Side"/> pixels and at most
/// <paramref name="Patches"/> squares of <paramref name="Patch"/> pixels. A larger one is shrunk on the way, and a place the
/// model names in it is another place in the picture Harness has.
/// </summary>
internal sealed record ImagePixelLimits(int Side, int Patch, int Patches)
{
    internal bool Fits(int width, int height) => Math.Max(width, height) <= Side && Squares(width) * Squares(height) <= Patches;

    /// <summary>The largest size of this shape that fits.</summary>
    internal (int Width, int Height) Largest(int width, int height)
    {
        var ratio = (double)Math.Min(width, height) / Math.Max(width, height);
        (int Width, int Height) Sized(int side)
        {
            var other = Math.Max((int)Math.Round(side * ratio, MidpointRounding.AwayFromZero), 1);
            return width >= height ? (side, other) : (other, side);
        }
        var (fits, over) = (1, Side + 1);
        while (fits + 1 < over)
        {
            var middle = (fits + over) / 2;
            var size = Sized(middle);
            if (Fits(size.Width, size.Height)) fits = middle; else over = middle;
        }
        return Sized(fits);
    }

    private long Squares(int length) => ((long)length + Patch - 1) / Patch;
}

/// <summary>What one provider and model may be sent, per modality (specification 16.3).</summary>
internal sealed record EffectiveMediaLimits(long ImageBytes, long VideoBytes, long AudioBytes, string Source, ImagePixelLimits? ImagePixels = null)
{
    internal long For(string mediaType) =>
        mediaType.StartsWith("video/", StringComparison.Ordinal) ? VideoBytes
        : mediaType.StartsWith("audio/", StringComparison.Ordinal) ? AudioBytes
        : ImageBytes;

    /// <summary>
    /// The most a file of this type may be and still fit the request's encoded allowance. The 25 MiB default
    /// keeps its older 28 MiB allowance, which base64 fills at about 22 MiB, so a file between those must be
    /// compressed like one over the limit: raw, the request would refuse it with nothing else to try.
    /// </summary>
    internal long SendableBytes(string mediaType) => Math.Min(For(mediaType), AllowanceBytes);

    /// <summary>What the request's encoded allowance holds of a raw file.</summary>
    internal long AllowanceBytes => (EncodedBudget - MediaLimits.DataUrlOverheadCharacters) / 4 * 3;

    /// <summary>The encoded allowance of one request group, large enough for the largest limit here.</summary>
    internal int EncodedBudget => MediaLimits.EncodedBudget(Math.Max(ImageBytes, Math.Max(VideoBytes, AudioBytes)));
}

/// <summary>
/// <c>effective_limit = min(adapter/model limit, operator override, deployment ceiling)</c>, and 25 MiB when
/// neither is known. No adapter declares a byte limit yet, so an unconfigured provider keeps today's value.
/// The ceiling on what reaches a model is lower than the ceiling on what Harness accepts and stores:
/// <see cref="ModelCeilingBytes"/> and <see cref="CeilingBytes"/>.
/// </summary>
internal static class MediaLimits
{
    internal const long DefaultBytes = 25L * 1024 * 1024;
    // The most an upload, a stored attachment or a recording may be. Above the model ceiling such a file
    // is only usable compressed.
    internal const long CeilingBytes = CompanionProtocol.RecordingBytesMax;
    // The most one request may carry. Every adapter writes a data URL as one JSON string, and
    // Utf8JsonWriter refuses a string over 166,666,666 characters: 119 MiB is the largest whole number of
    // MiB whose base64 and prefix fit. It also keeps a request's memory well inside the server's limit.
    internal const long ModelCeilingBytes = 119L * 1024 * 1024;
    // tool_media_previews keeps its 25 MiB CHECK: a larger file is viewed, not retained in PostgreSQL.
    internal const long PreviewBytes = 25L * 1024 * 1024;
    internal const string OverrideField = "mediaLimitBytes";
    internal const string SourceDefault = "default";
    internal const string SourceAdapter = "adapter";
    internal const string SourceOverride = "override";

    /// <summary>What <c>media_view</c> can send to a model. Everything else keeps the ordinary file limit.</summary>
    internal static readonly IReadOnlyList<string> ModelMediaTypes =
        ["image/png", "image/jpeg", "image/webp", "video/mp4", "video/webm", "video/x-matroska", "audio/wav"];

    /// <summary>The one modality's limit; the source names what decided it.</summary>
    internal static (long Bytes, string Source) Effective(long? adapter, long? operatorOverride)
    {
        var known = new[] { adapter, operatorOverride }.Where(value => value is > 0).Select(value => value!.Value).ToArray();
        if (known.Length == 0) return (Math.Min(DefaultBytes, ModelCeilingBytes), SourceDefault);
        var minimum = known.Min();
        return (Math.Min(minimum, ModelCeilingBytes), operatorOverride == minimum ? SourceOverride : SourceAdapter);
    }

    internal static EffectiveMediaLimits Resolve(string configurationJson, ProviderMediaLimits? adapter)
    {
        var configured = Override(configurationJson);
        var image = Effective(adapter?.ImageBytes, configured);
        var video = Effective(adapter?.VideoBytes, configured);
        var audio = Effective(adapter?.AudioBytes, configured);
        var source = new[] { image.Source, video.Source, audio.Source }.Contains(SourceOverride) ? SourceOverride
            : new[] { image.Source, video.Source, audio.Source }.Contains(SourceAdapter) ? SourceAdapter : SourceDefault;
        return new(image.Bytes, video.Bytes, audio.Bytes, source, adapter?.ImagePixels);
    }

    internal static EffectiveMediaLimits Resolve(ProviderConfig provider, HarnessProviderModelSupport? support) =>
        Resolve(provider.ConfigurationJson, support?.MediaLimits);

    internal static long? Override(string configurationJson)
    {
        if (string.IsNullOrEmpty(configurationJson)) return null;
        using var document = JsonDocument.Parse(configurationJson);
        return document.RootElement.ValueKind == JsonValueKind.Object
            && document.RootElement.TryGetProperty(OverrideField, out var value)
            && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var bytes) && bytes > 0 ? bytes : null;
    }

    // A data URL's prefix, as EncodedBudget allows for it at any larger limit.
    internal const int DataUrlOverheadCharacters = 1024;

    /// <summary>
    /// Base64 needs <c>4 x ceil(raw / 3)</c> characters plus a data URL prefix. The default keeps today's
    /// exact allowance; a larger limit gets what one file at that limit needs.
    /// </summary>
    internal static int EncodedBudget(long limitBytes)
    {
        if (limitBytes <= DefaultBytes) return HarnessProviderLimits.MaxMediaInputBytes;
        return checked((int)(4 * ((limitBytes + 2) / 3) + DataUrlOverheadCharacters));
    }

    internal static string Describe(long bytes) => bytes >= 1024 * 1024
        ? (bytes / (1024d * 1024)).ToString("0.#", CultureInfo.InvariantCulture) + " MiB"
        : bytes.ToString(CultureInfo.InvariantCulture) + " bytes";
}

/// <summary>Server-owned media locations, beside the workspaces and outside every agent root.</summary>
internal static class MediaStorage
{
    internal const string RootDirectory = ".harness-media";
    internal const string DerivedDirectory = "derived";
    internal const string JobsDirectory = "jobs";
    internal const string TransfersDirectory = "transfers";
    internal const string InputFile = "input";

    // In the conversation's root, unlike the rest here.
    internal const string DeviceOutputs = ".harness/device-output";
    internal static string DeviceOutputPath(Guid executionId, string fileName) => $"{DeviceOutputDirectory(executionId)}/{fileName}";
    internal static string DeviceOutputDirectory(Guid executionId) => $"{DeviceOutputs}/{executionId:N}";
}

/// <summary>A loud refusal the model or UI receives as a normal failed result (specification 16.3).</summary>
internal sealed class MediaRefusalException(string code, string message, string? file = null, long? limit = null, string? floor = null, bool retryable = false) : IOException(message)
{
    internal string Code { get; } = code;
    internal string ToolResult() => ModelInputJson.Serialize(new
    {
        status = Code,
        code = Code,
        executed = false,
        retryable,
        file,
        limit_bytes = limit,
        floor_reached = floor,
        error = TextBounds.BoundDiagnostic(Message, 1000)
    });
}

// Ogg sound is only ever a source: every attempt on it writes WAV.
internal enum MediaKind { Image, Video, Wav, Ogg }

/// <summary>What a file is, as far as compression needs to know, and what an attempt produced.</summary>
internal sealed record MediaFacts(MediaKind Kind, int Width, int Height, double DurationSeconds, double? FrameRate, bool HasAudio, int Channels, int SampleRate, long Bytes);

/// <summary>One bounded instruction for the execution container: numbers and names, never paths or argv.</summary>
internal sealed record MediaCompressionAttempt(
    Guid JobId, string Kind, string SourceFormat, string OutputName, int TimeoutSeconds,
    int? Width = null, int? Height = null, int? Quality = null, long? VideoBitsPerSecond = null, int? FramesPerSecond = null,
    int? SampleRate = null, bool Mono = false, bool HasAudio = false);

internal sealed record MediaCompressionOutcome(bool Succeeded, string? Error);

/// <summary>
/// The owner's rule: compress if still usable, otherwise refuse loudly. Pure planning, so the floors and
/// their steps can be tested without running a codec. The floors are product defaults (16.3).
/// </summary>
internal static class MediaCompressionPlan
{
    internal const int MaxAttempts = 3;
    internal const int ImageFloorSide = 1024;
    internal const int VideoFloorShortSide = 480;
    internal const int VideoFloorFps = 5;
    internal const int WavFloorRate = 16_000;
    private const int ImageMaxSide = 8192;
    private const long ImageMaxPixels = 16_777_216;
    private const int VideoMaxSide = 4096;
    private const long VideoMaxPixels = 8_000_000;

    internal static string FloorDescription(MediaKind kind) => kind switch
    {
        MediaKind.Image => $"longest side {ImageFloorSide} pixels, or the source's if smaller",
        MediaKind.Video => $"shortest side {VideoFloorShortSide} pixels at {VideoFloorFps} fps, or the source's if lower",
        _ => $"mono {WavFloorRate / 1000} kHz PCM"
    };

    /// <summary>The next attempt, or null when no further step exists. Attempts step toward the floors, and never below.</summary>
    internal static MediaCompressionAttempt? Next(Guid jobId, MediaFacts source, string sourceFormat, long limitBytes, int attempt, long? lastBytes, int timeoutSeconds)
    {
        if (attempt >= MaxAttempts) return null;
        return source.Kind switch
        {
            MediaKind.Image => NextImage(jobId, source, sourceFormat, limitBytes, attempt, lastBytes, timeoutSeconds),
            MediaKind.Video => NextVideo(jobId, source, sourceFormat, limitBytes, attempt, timeoutSeconds),
            _ => NextWav(jobId, source, sourceFormat, limitBytes, attempt, timeoutSeconds)
        };
    }

    private static MediaCompressionAttempt NextImage(Guid jobId, MediaFacts source, string format, long limit, int attempt, long? lastBytes, int timeout)
    {
        var longest = Math.Max(source.Width, source.Height);
        var fit = Math.Min(1d, Math.Min((double)ImageMaxSide / longest, Math.Sqrt((double)ImageMaxPixels / ((long)source.Width * source.Height))));
        var floor = Math.Min(1d, (double)Math.Min(ImageFloorSide, longest) / longest);
        // Re-encode first; then downscale by what the last result says is needed; then the floor.
        var scale = attempt switch
        {
            0 => fit,
            1 when lastBytes is > 0 => Math.Max(floor, Math.Min(fit, fit * Math.Sqrt(0.9 * limit / lastBytes.Value))),
            1 => Math.Max(floor, fit * 0.7),
            _ => Math.Min(fit, floor)
        };
        var (width, height) = Scaled(source.Width, source.Height, scale, even: false);
        var jpeg = format == "jpeg_pipe";
        return new(jobId, "image", format, jpeg ? "output.jpg" : "output.webp", timeout, width, height, attempt switch { 0 => 85, 1 => 75, _ => 60 });
    }

    private static MediaCompressionAttempt NextVideo(Guid jobId, MediaFacts source, string format, long limit, int attempt, int timeout)
    {
        var shortest = Math.Min(source.Width, source.Height);
        var fit = Math.Min(1d, Math.Min((double)VideoMaxSide / Math.Max(source.Width, source.Height), Math.Sqrt((double)VideoMaxPixels / ((long)source.Width * source.Height))));
        var floorShort = Math.Min(VideoFloorShortSide, shortest);
        var floor = (double)floorShort / shortest;
        var scale = attempt switch { 0 => fit, 1 => Math.Max(floor, Math.Min(fit, 0.7)), _ => Math.Min(fit, floor) };
        var sourceRate = source.FrameRate ?? 30;
        var floorRate = Math.Min(VideoFloorFps, sourceRate);
        var rate = Math.Min(MediaCompressionRunner.MaximumFramesPerSecond, attempt switch { 0 => sourceRate, 1 => Math.Max(floorRate, Math.Min(sourceRate, 15)), _ => floorRate });
        var (width, height) = Scaled(source.Width, source.Height, scale, even: true);
        // Leaves room for the container and a small mono audio track.
        var audioBits = source.HasAudio ? 64_000L : 0L;
        var total = 8 * limit * 92 / 100 / Math.Max(1L, (long)Math.Ceiling(source.DurationSeconds));
        var bitrate = Math.Max(32_000L, (total - audioBits) * (attempt switch { 0 => 100, 1 => 85, _ => 70 }) / 100);
        return new(jobId, "video", format, "output.mp4", timeout, width, height, null, bitrate,
            (int)Math.Max(1, Math.Ceiling(rate)), HasAudio: source.HasAudio);
    }

    // Every step changes something, and one whose samples alone are over the limit is not run.
    private static MediaCompressionAttempt? NextWav(Guid jobId, MediaFacts source, string format, long limit, int attempt, int timeout)
    {
        var rate = Math.Min(source.SampleRate, MediaCompressionRunner.MaximumSampleRate);
        var steps = new List<(int Rate, bool Mono)>();
        if (source.Kind == MediaKind.Ogg) steps.Add((rate, false));
        if (source.Channels > 1) steps.Add((rate, true));
        if (rate > WavFloorRate) steps.Add((WavFloorRate, true));
        steps.RemoveAll(step => SampleBytes(source, step.Rate, step.Mono) > limit);
        return attempt < steps.Count
            ? new(jobId, "wav", format, "output.wav", timeout, SampleRate: steps[attempt].Rate, Mono: steps[attempt].Mono)
            : null;
    }

    /// <summary>What sound takes as 16-bit PCM at its floor: more than the limit means no attempt can fit.</summary>
    internal static double FloorSampleBytes(MediaFacts source) => SampleBytes(source, Math.Min(source.SampleRate, WavFloorRate), mono: true);

    private static double SampleBytes(MediaFacts source, int rate, bool mono) => source.DurationSeconds * rate * 2 * (mono ? 1 : source.Channels);

    internal static (int Width, int Height) Scaled(int width, int height, double scale, bool even)
    {
        int Round(int value)
        {
            var scaled = (int)Math.Round(value * scale);
            return Math.Max(even ? 2 : 1, even ? scaled & ~1 : scaled);
        }
        return (Round(width), Round(height));
    }

    /// <summary>The output is used only if it fits, passed inspection (the caller's), and is still the same media at no less than the floors.</summary>
    internal static string? Unusable(MediaFacts source, MediaFacts output, long limitBytes)
    {
        if (output.Bytes > limitBytes) return $"it is still {MediaLimits.Describe(output.Bytes)}";
        switch (source.Kind)
        {
            case MediaKind.Image:
                {
                    var longest = Math.Max(output.Width, output.Height);
                    if (longest < Math.Min(ImageFloorSide, Math.Max(source.Width, source.Height))) return $"its longest side is {longest} pixels";
                    if (output.Width > source.Width || output.Height > source.Height) return "it was upscaled";
                    if (Math.Abs((double)output.Width / output.Height - (double)source.Width / source.Height) > 0.02 * source.Width / source.Height + 2d / output.Height)
                        return "its shape changed";
                    return null;
                }
            case MediaKind.Video:
                {
                    var shortest = Math.Min(output.Width, output.Height);
                    // Even dimensions for the encoder can round a side down by one pixel.
                    if (shortest + 1 < Math.Min(VideoFloorShortSide, Math.Min(source.Width, source.Height))) return $"its shortest side is {shortest} pixels";
                    if (output.FrameRate is { } rate && rate + 0.5 < Math.Min(VideoFloorFps, source.FrameRate ?? VideoFloorFps)) return $"it has {rate:0.#} fps";
                    return TrimmedFrom(source, output);
                }
            default:
                if (source.Kind == MediaKind.Wav && output.Channels != 1 && source.Channels != 1) return "it is not mono";
                if (output.SampleRate < Math.Min(WavFloorRate, source.SampleRate)) return $"it has {output.SampleRate} Hz";
                return TrimmedFrom(source, output);
        }
    }

    // Compression may never trim: a shorter result is a different piece of media.
    private static string? TrimmedFrom(MediaFacts source, MediaFacts output) =>
        output.DurationSeconds + Math.Max(0.5, source.DurationSeconds * 0.01) < source.DurationSeconds
            ? $"it lost {source.DurationSeconds - output.DurationSeconds:0.#} seconds" : null;
}
