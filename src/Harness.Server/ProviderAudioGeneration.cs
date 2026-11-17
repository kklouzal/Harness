using Npgsql;
using System.Globalization;
using System.Text.Json;

/// <summary>What an audio-generation request asks for: music, or a sound effect (docs/media.md#generated-audio).</summary>
internal enum AudioGenerationKind
{
    Music,
    SoundEffect
}

/// <summary>
/// One audio clip to generate. <see cref="Guidance"/> and <see cref="NegativePrompt"/> are music-only controls: a negative
/// prompt needs guidance above 1, the servers' own rule. A null <see cref="Seed"/> asks the server for a random one.
/// With a <see cref="Source"/> the clip starts from that audio (docs/media.md#audio-sources): a variation of it at
/// <see cref="Strength"/> (the server's 0.65 when null), or, with a section, the source with
/// <see cref="SectionStart"/>–<see cref="SectionEnd"/> seconds generated anew (a section past the source's end extends
/// it). <see cref="SourceWave"/> is the decoded source WAV (in memory) the provider uploads, set by Harness once it is resolved.
/// </summary>
internal sealed record ProviderAudioGenerationRequest(
    string Prompt, AudioGenerationKind Kind, double DurationSeconds, long? Seed = null,
    string? NegativePrompt = null, double Guidance = 1, AudioSourceReference? Source = null, double? Strength = null,
    double? SectionStart = null, double? SectionEnd = null, ReadOnlyMemory<byte>? SourceWave = null)
{
    internal const double DefaultStrength = 0.65;

    /// <summary>What the server is asked for: new audio, a variation of the source, or a section of it made anew.</summary>
    internal string Mode => Source is null ? "new" : SectionStart is null ? "variation" : "section";
}

/// <summary>A validated, encoded clip (Ogg Opus) with its measured duration and the seed the server reported, if any.</summary>
internal sealed record ProviderGeneratedAudio(byte[] Content, string MediaType, double DurationSeconds, long? Seed);

internal interface IProviderAudioGenerationCapability
{
    Task<ProviderGeneratedAudio> GenerateAsync(
        ProviderConfig provider, ProviderAudioGenerationRequest request, CancellationToken cancellationToken);
}

internal static class ProviderAudioGenerationContract
{
    // The Stable Audio servers' own bounds (prompt and negative prompt at most 2000 characters; music 1–380 s, sound
    // effects 1–30 s; seed 0–2147483647; guidance 1–8).
    internal const int MaxPromptCharacters = 2_000;
    internal const double MinDurationSeconds = 1;
    internal const double MaxMusicSeconds = 380;
    internal const double MaxSoundEffectSeconds = 30;
    internal const long MaxSeed = int.MaxValue;
    internal const double MinGuidance = 1;
    internal const double MaxGuidance = 8;
    internal const string MediaType = "audio/ogg";
    // The time a source WAV may differ from what is needed and still count as covering it (one encoder frame and change).
    internal const double SourceToleranceSeconds = 0.1;
    // A stored clip fits one Cloak file attachment, so the same bytes reach the web, a Cloak text channel and a voice
    // channel. Ogg Opus at 128 kb/s keeps a 380 s clip near 6 MB (review/whole-audit-20261106/audiogen.md).
    internal const int MaxClipBytes = (int)CloakOutboundAttachmentLimits.MaxFileBytes;

    internal static double MaxDuration(AudioGenerationKind kind) =>
        kind == AudioGenerationKind.Music ? MaxMusicSeconds : MaxSoundEffectSeconds;

    internal static ProviderPurpose Purpose(AudioGenerationKind kind) =>
        kind == AudioGenerationKind.Music ? ProviderPurpose.MusicGeneration : ProviderPurpose.SoundEffectGeneration;

    internal static string Name(AudioGenerationKind kind) => kind == AudioGenerationKind.Music ? "music" : "sound_effect";

    internal static ProviderAudioGenerationRequest Validate(ProviderAudioGenerationRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!Enum.IsDefined(request.Kind))
            throw new ArgumentException("Audio kind must be music or sound_effect.");
        if (!ValidPrompt(request.Prompt))
            throw new ArgumentException($"prompt must contain 1–{MaxPromptCharacters} Unicode characters.");
        var maximum = MaxDuration(request.Kind);
        if (!double.IsFinite(request.DurationSeconds) || request.DurationSeconds < MinDurationSeconds
            || request.DurationSeconds > maximum)
            throw new ArgumentException(request.Kind == AudioGenerationKind.Music
                ? $"Music duration_seconds must be from 1 to {MaxMusicSeconds:0}."
                : $"Sound-effect duration_seconds must be from 1 to {MaxSoundEffectSeconds:0}; use kind music for longer audio.");
        if (request.Seed is < 0 or > MaxSeed)
            throw new ArgumentException($"seed must be a whole number from 0 to {MaxSeed}.");
        if (!double.IsFinite(request.Guidance) || request.Guidance < MinGuidance || request.Guidance > MaxGuidance)
            throw new ArgumentException("guidance must be from 1 to 8.");
        if (request.Kind == AudioGenerationKind.SoundEffect && (request.NegativePrompt is not null || request.Guidance != MinGuidance))
            throw new ArgumentException("negative_prompt and guidance apply to music only.");
        if (request.NegativePrompt is not null)
        {
            if (!ValidPrompt(request.NegativePrompt))
                throw new ArgumentException($"negative_prompt must contain 1–{MaxPromptCharacters} Unicode characters.");
            if (request.Guidance <= MinGuidance)
                throw new ArgumentException("negative_prompt needs guidance above 1 (for example 3).");
        }
        if (request.Source is null)
        {
            if (request.Strength is not null || request.SectionStart is not null || request.SectionEnd is not null)
                throw new ArgumentException("strength, section_start and section_end need a source.");
            if (request.SourceWave is not null) throw new ArgumentException("Source audio needs a source.");
            return request;
        }
        if (request.Strength is { } strength && (!double.IsFinite(strength) || strength is < 0 or > 1))
            throw new ArgumentException("strength must be from 0 to 1.");
        if (request.SectionStart is null && request.SectionEnd is not null)
            throw new ArgumentException("section_end needs section_start.");
        // A section given only its start runs to the clip's end: "continue it from section_start" (gemma4 leaves
        // section_end out when it extends a clip, round 46).
        if (request.SectionStart is not null && request.SectionEnd is null)
            request = request with { SectionEnd = request.DurationSeconds };
        if (request.SectionStart is { } start)
        {
            if (request.Strength is not null)
                throw new ArgumentException("strength is for a variation; a section (section_start, section_end) is made anew.");
            var end = request.SectionEnd!.Value;
            if (!double.IsFinite(start) || !double.IsFinite(end) || start < 0 || end > request.DurationSeconds || start >= end)
                throw new ArgumentException("The section must satisfy 0 <= section_start < section_end <= duration_seconds.");
        }
        return request;
    }

    // Python counts code points, as EnumerateRunes does.
    internal static bool ValidPrompt(string? value) => !string.IsNullOrWhiteSpace(value)
        && value.Length <= MaxPromptCharacters * 2 && value == value.Trim()
        && TextBounds.IsPersistable(value)
        && value.EnumerateRunes().Count() <= MaxPromptCharacters;

    internal static ProviderGeneratedAudio Validate(ProviderGeneratedAudio? audio, ProviderAudioGenerationRequest request)
    {
        if (audio is null || audio.Content is not { Length: > 0 and <= MaxClipBytes }
            || audio.MediaType != MediaType || !audio.Content.AsSpan().StartsWith("OggS"u8)
            || !double.IsFinite(audio.DurationSeconds)
            || Math.Abs(audio.DurationSeconds - request.DurationSeconds) > GeneratedAudioEncoder.DurationToleranceSeconds
            || audio.Seed is < 0 or > MaxSeed)
            throw new ProviderProtocolException("Audio provider returned an invalid or oversized clip.");
        return audio;
    }
}

/// <summary>
/// Resolves the default provider for the requested kind and generates through it. A sound effect uses the sound-effect
/// default; with none set, it uses the music default when that provider's type can make sound effects. A default that is
/// set but disabled is an error, not a reason to fall back.
/// </summary>
internal sealed class ProviderAudioGenerationService(
    IProviderRegistryReader registry, ProviderAdapterCatalog adapters)
{
    internal async Task<(ProviderGeneratedAudio Audio, ProviderConfig Provider)> GenerateAsync(
        Guid ownerUserId, ProviderAudioGenerationRequest request, CancellationToken cancellationToken)
    {
        if (ownerUserId == Guid.Empty) throw new ArgumentException("Owner user ID is required.", nameof(ownerUserId));
        request = ProviderAudioGenerationContract.Validate(request);
        var provider = await ResolveAsync(ownerUserId, request.Kind, cancellationToken);
        var audio = ProviderAudioGenerationContract.Validate(
            await adapters.ResolveCapability<IProviderAudioGenerationCapability>(provider.Type)
                .GenerateAsync(provider, request, cancellationToken), request);
        cancellationToken.ThrowIfCancellationRequested();
        return (audio, provider);
    }

    private async Task<ProviderConfig> ResolveAsync(Guid ownerUserId, AudioGenerationKind kind, CancellationToken cancellationToken)
    {
        var purpose = ProviderAudioGenerationContract.Purpose(kind);
        var provider = kind == AudioGenerationKind.SoundEffect
            ? await registry.GetDefaultSoundEffectGenerationAsync(ownerUserId, cancellationToken)
              ?? await registry.GetDefaultMusicGenerationAsync(ownerUserId, cancellationToken)
            : await registry.GetDefaultMusicGenerationAsync(ownerUserId, cancellationToken);
        if (provider is null || !provider.Enabled || !adapters.TryGetDescriptor(provider.Type, out var descriptor)
            || !descriptor.Supports(purpose, provider.UseFor)
            || !adapters.TryResolveCapability<IProviderAudioGenerationCapability>(provider.Type, out _))
            throw new ProviderUnavailableException(kind == AudioGenerationKind.Music
                ? "No audio was generated: configure an enabled music-generation default provider in Settings first."
                : "No audio was generated: configure an enabled sound-effect default provider in Settings, or a music default that can make sound effects.");
        return provider;
    }
}

internal static class GenerateAudioTool
{
    internal const string Name = "generate_audio";
    internal static readonly HarnessToolDefinition ToolDefinition = new(
        Name,
        "A new version, remix, cover or extension of existing audio (a clip, file, YouTube link, the song that just played, " +
        "what someone said) needs source. Play a real sound only when the person asks to hear one, or a scene or game you are running reaches one: music (a " +
        "song, jingle, soundtrack, fanfare or lullaby), humming or whistling, a beat, ambience, or a sound effect or imitation, " +
        "e.g. 'it's too quiet in here, put something on', 'what does X sound like?', 'set the scene', the bard picks up her lute. " +
        "Everything else is words, never sound: jokes, puns, stories, poems, songs or tributes in your own words, praise, " +
        "speech, recommendations, describing a sound, figures of speech. When in doubt, use words. The clip plays exactly where " +
        "you call this, in chat and voice: write up to the moment, call it where the sound belongs, then carry on; never " +
        "announce, point to or describe it. Instrumental, no lyrics. Takes seconds to minutes; cancelled work may run; no blind retry.",
        JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = new
            {
                prompt = new
                {
                    type = "string",
                    minLength = 1,
                    maxLength = ProviderAudioGenerationContract.MaxPromptCharacters,
                    description = "Music: genre, mood, instruments, tempo (BPM). Sound effect: the source, action, space and distance."
                },
                kind = new
                {
                    type = "string",
                    @enum = new[] { "music", "sound_effect" }
                },
                duration_seconds = new
                {
                    type = "number",
                    minimum = ProviderAudioGenerationContract.MinDurationSeconds,
                    maximum = ProviderAudioGenerationContract.MaxMusicSeconds,
                    description = "Clip length; at most 30 for sound_effect."
                },
                seed = new
                {
                    type = "integer",
                    minimum = 0,
                    maximum = ProviderAudioGenerationContract.MaxSeed,
                    description = "Reuse a result's seed with the same prompt to reproduce it; omit for a new variation."
                },
                negative_prompt = new
                {
                    type = "string",
                    minLength = 1,
                    maxLength = ProviderAudioGenerationContract.MaxPromptCharacters,
                    description = "Music only: sounds to avoid; needs guidance above 1."
                },
                guidance = new
                {
                    type = "number",
                    minimum = ProviderAudioGenerationContract.MinGuidance,
                    maximum = ProviderAudioGenerationContract.MaxGuidance,
                    description = "Music only: prompt adherence, default 1 (recommended); 3–5 with negative_prompt."
                },
                source = new
                {
                    type = "string",
                    maxLength = AudioSourceReference.MaxCharacters,
                    description = "Existing audio: last_clip (newest clip), a workspace_path, a YouTube link, played (song just played; " +
                        "played:2 one before) or speech:NAME (NAME's voice, last 5 min)."
                },
                strength = new
                {
                    type = "number",
                    minimum = 0,
                    maximum = 1,
                    description = "Variation distance from source, default 0.65."
                },
                section_start = new
                {
                    type = "number",
                    minimum = 0,
                    description = "With section_end: remake just these seconds; past the source's end extends it."
                },
                section_end = new { type = "number", minimum = 0 }
            },
            required = new[] { "prompt", "kind", "duration_seconds" },
            additionalProperties = false
        }), RequiresStrictArguments: false);

    internal static bool TryParseArguments(string json, out ProviderAudioGenerationRequest? arguments, out string? error)
    {
        if (TryParseCore(json, out arguments, out error)) return true;
        arguments = null;
        if (!error!.Contains("No audio was generated", StringComparison.Ordinal)) error += " No audio was generated.";
        return false;
    }

    private static bool TryParseCore(string json, out ProviderAudioGenerationRequest? arguments, out string? error)
    {
        arguments = null;
        if (!AttachmentToolJson.TryParseObject(json, Name,
                ["prompt", "kind", "duration_seconds", "seed", "negative_prompt", "guidance", "source", "strength", "section_start",
                    "section_end"], out var document, out error))
        {
            error += " No audio was generated. Use prompt, kind and duration_seconds (all required); optional: seed, " +
                "negative_prompt, guidance, source, strength, section_start, section_end.";
            return false;
        }
        using (document)
        {
            var root = document.RootElement;
            if (!AttachmentToolJson.TryRequiredString(root, Name, "prompt",
                    ProviderAudioGenerationContract.MaxPromptCharacters * 2, true, out var prompt, out error)) return false;
            if (!AttachmentToolJson.TryRequiredString(root, Name, "kind", 20, false, out var kindName, out error)) return false;
            if (kindName is not ("music" or "sound_effect"))
            {
                error = $"{Name} argument 'kind' must be music or sound_effect.";
                return false;
            }
            if (!root.TryGetProperty("duration_seconds", out var durationElement)
                || durationElement.ValueKind != JsonValueKind.Number || !durationElement.TryGetDouble(out var duration))
            {
                error = $"{Name} requires number argument 'duration_seconds'.";
                return false;
            }
            long? seed = null;
            if (root.TryGetProperty("seed", out var seedElement))
            {
                if (seedElement.ValueKind != JsonValueKind.Number || !seedElement.TryGetInt64(out var parsedSeed))
                {
                    error = $"{Name} argument 'seed' must be a whole number.";
                    return false;
                }
                seed = parsedSeed;
            }
            string? negativePrompt = null;
            if (root.TryGetProperty("negative_prompt", out _) && !AttachmentToolJson.TryRequiredString(root, Name,
                    "negative_prompt", ProviderAudioGenerationContract.MaxPromptCharacters * 2, true, out negativePrompt, out error))
                return false;
            var guidance = ProviderAudioGenerationContract.MinGuidance;
            if (root.TryGetProperty("guidance", out var guidanceElement)
                && (guidanceElement.ValueKind != JsonValueKind.Number || !guidanceElement.TryGetDouble(out guidance)))
            {
                error = $"{Name} argument 'guidance' must be a number.";
                return false;
            }
            AudioSourceReference? source = null;
            if (root.TryGetProperty("source", out _))
            {
                if (!AttachmentToolJson.TryRequiredString(root, Name, "source", AudioSourceReference.MaxCharacters, true,
                        out var sourceText, out error)) return false;
                if (!AudioSourceReference.TryParse(sourceText!, out source, out error)) return false;
            }
            if (!TryOptionalNumber(root, "strength", out var strength, out error)
                || !TryOptionalNumber(root, "section_start", out var sectionStart, out error)
                || !TryOptionalNumber(root, "section_end", out var sectionEnd, out error)) return false;
            var request = new ProviderAudioGenerationRequest(prompt!,
                kindName == "music" ? AudioGenerationKind.Music : AudioGenerationKind.SoundEffect,
                duration, seed, negativePrompt, guidance, source, strength, sectionStart, sectionEnd);
            try { arguments = ProviderAudioGenerationContract.Validate(request); }
            catch (ArgumentException exception)
            {
                error = exception.Message;
                return false;
            }
            return true;
        }
    }

    private static bool TryOptionalNumber(JsonElement root, string name, out double? value, out string? error)
    {
        value = null;
        error = null;
        if (!root.TryGetProperty(name, out var element)) return true;
        if (element.ValueKind != JsonValueKind.Number || !element.TryGetDouble(out var number))
        {
            error = $"{Name} argument '{name}' must be a number.";
            return false;
        }
        value = number;
        return true;
    }

    /// <summary>The seconds as the receipt and the provider see them: invariant, without trailing zeros.</summary>
    internal static string Seconds(double value) => value.ToString("0.###", CultureInfo.InvariantCulture);
}

internal static class AudioGenerationAvailability
{
    /// <summary>
    /// True while an enabled music or sound-effect default is configured: the condition for offering generate_audio. Read in
    /// the caller's owner transaction, where the instance defaults and shared providers are visible.
    /// </summary>
    internal static async Task<bool> ConfiguredAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            SELECT EXISTS(SELECT 1 FROM provider_defaults d
                JOIN providers p ON p.id IN (d.default_music_generation_provider_id, d.default_sound_effect_generation_provider_id)
                    AND p.owner_user_id IS NULL AND p.enabled AND p.retiring_at IS NULL
                WHERE d.owner_user_id IS NULL)
            """, connection, transaction);
        return (bool)(await command.ExecuteScalarAsync(cancellationToken))!;
    }
}
