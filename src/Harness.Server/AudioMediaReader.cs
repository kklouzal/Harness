using System.Security.Cryptography;
using System.Text.Json;

// Matches OpenAI-compatible input_audio: bounded base64 WAV, never a URL or
// durable transcript field. The actual selected model must admit these bytes.
internal sealed record HarnessAudioInput(string Data, string Format = "wav");

internal static class AudioMediaReader
{
    internal static HarnessToolResult Read(string path, byte[] bytes)
    {
        if (bytes.Length == 0 || bytes.Length > MediaLimits.CeilingBytes)
            throw new IOException("Raw audio input requires a nonempty WAV file of at most 25 MiB.");
        try
        {
            var validation = new WaveAudioValidation();
            validation.Consume(bytes);
            validation.Complete();
            if (!validation.IsUncompressed)
                throw new IOException("Raw audio input requires uncompressed PCM or IEEE-float WAV so decoded sample storage is bounded by the actual file. Prepare a bounded, lossless PCM/float WAV explicitly; this is a codec boundary, not a claim that the model cannot analyze sound.");
        }
        catch (ProviderProtocolException exception)
        {
            throw new IOException("Raw audio input requires a valid, complete WAV container.", exception);
        }
        var hash = SHA256.HashData(bytes);
        var receipt = JsonSerializer.Serialize(new
        {
            status = "raw_audio_input",
            workspace_path = path,
            media_type = "audio/wav",
            byte_length = bytes.Length,
            sha256 = Convert.ToHexStringLower(hash),
            processing = "Original WAV bytes; no speech transcription, resampling or channel mixing. The selected model's actual multimodal admission controls support.",
            retention = "Audio is supplied live only after model admission and is not replayed after this step. Record observations now; call media_view again when needed. The workspace file may have changed."
        });
        return new(receipt, true, Audio: new(Convert.ToBase64String(bytes)),
            MediaPreview: new(bytes, "audio/wav", hash));
    }
}
