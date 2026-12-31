using System.Text.Json;

/// <summary>A video call; its pictures are still workspace paths. What is null is left to the video server.</summary>
internal sealed record VideoGenerateArguments(string StartImage, string Prompt, string? Sound, string? EndImage, double? Seconds,
    VideoSize Size, VideoQuality Quality, string? Model) : ImageToolArguments;

internal static class VideoGenerateTool
{
    internal const string Name = "video_generate";
    internal static readonly HarnessToolDefinition ToolDefinition = new(
        Name,
        "Make a short video with sound (MP4) from a start picture, in its shape; for one from words alone, make that picture with " +
        "image_generate first. Takes minutes, so use background. Auto-attaches.",
        JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = new
            {
                start_image = ImageTools.SourceImage,
                prompt = new
                {
                    type = "string",
                    minLength = 1,
                    maxLength = ProviderVideoContract.MaxPromptCharacters,
                    description = "What happens: movement of the subject and the camera. The picture already shows the scene."
                },
                sound = new
                {
                    type = "string",
                    minLength = 1,
                    maxLength = ProviderVideoContract.MaxSoundCharacters,
                    description = "What is heard, including spoken words; default: what fits the scene."
                },
                end_image = new { type = "string", minLength = 1, maxLength = FileTools.MaxPathLength, description = "Picture it ends with." },
                duration_seconds = new { type = "number", minimum = 1, maximum = ProviderVideoContract.MaxSeconds, description = "Usually 5 (default) to 15." },
                size = new { type = "string", @enum = new[] { "small", "medium", "large" }, @default = "medium", description = "Larger takes much longer." },
                quality = new { type = "string", @enum = new[] { "fast", "best" }, @default = "fast", description = "best keeps closer to picture and prompt; takes several times longer." },
                model = new
                {
                    type = "string",
                    minLength = 1,
                    maxLength = ProviderVideoContract.MaxModelCharacters,
                    description = "Only if the user wants a certain one; a wrong name lists them."
                },
                background = BackgroundStart.BackgroundSchema,
                yield = BackgroundStart.YieldSchema
            },
            required = new[] { "start_image", "prompt" },
            additionalProperties = false
        }), RequiresStrictArguments: false);

    internal static readonly string[] Fields = ["start_image", "prompt", "sound", "end_image", "duration_seconds", "size", "quality", "model"];

    internal static VideoGenerateArguments Parse(JsonElement root)
    {
        double? seconds = root.TryGetProperty("duration_seconds", out var given) ? ImageTools.Number(given, "duration_seconds") : null;
        if (seconds is < 1 or > ProviderVideoContract.MaxSeconds)
            throw new ArgumentException($"duration_seconds must be from 1 to {ProviderVideoContract.MaxSeconds}.");
        return new(ImageTools.ImagePath(root, Name, "start_image"),
            Text("prompt", ProviderVideoContract.MaxPromptCharacters),
            Optional("sound", ProviderVideoContract.MaxSoundCharacters),
            root.TryGetProperty("end_image", out _) ? ImageTools.ImagePath(root, Name, "end_image") : null,
            seconds,
            ImageTools.Choice(root, Name, "size", "medium", "small", "medium", "large") switch
            {
                "small" => VideoSize.Small,
                "large" => VideoSize.Large,
                _ => VideoSize.Medium
            },
            ImageTools.Choice(root, Name, "quality", "fast", "fast", "best") == "best" ? VideoQuality.Best : VideoQuality.Fast,
            Optional("model", ProviderVideoContract.MaxModelCharacters));

        string? Optional(string name, int maximum) => root.TryGetProperty(name, out _) ? Text(name, maximum) : null;
        string Text(string name, int maximum)
        {
            var value = ImageTools.Text(root, Name, name, maximum);
            return TextBounds.IsPersistable(value) ? value : throw new ArgumentException($"{Name} argument '{name}' has characters that cannot be stored.");
        }
    }
}
