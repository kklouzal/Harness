using System.Text;
using System.Text.Json;

internal sealed record ProviderImageGenerationRequest(
    string Prompt, string NegativePrompt, string Mode = "txt2img",
    string? SourceImagePath = null, string? SourceImageBase64 = null);

// Dimensions describe the requested canvas, not independently decoded image metadata.
internal sealed record ProviderGeneratedImage(byte[] Content, string MediaType, int Width, int Height, long? Seed);

internal interface IProviderImageGenerationCapability
{
    Task<ProviderGeneratedImage> GenerateAsync(
        ProviderConfig provider, ProviderImageGenerationRequest request, CancellationToken cancellationToken);
}

internal static class ProviderImageGenerationContract
{
    internal const int MaxPromptCharacters = 4_000;
    internal const int MaxImageBytes = checked((int)AttachmentLimits.MaxFileBytes);
    internal const int ImageSize = 1024;
    internal const int MaxSourceImageBytes = 6 * 1024 * 1024;
    internal const int MaxSourceImageBase64Characters = 8 * 1024 * 1024;

    internal static ProviderImageGenerationRequest Validate(ProviderImageGenerationRequest request, bool requireResolvedSource = true)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!ValidPrompt(request.Prompt) || !ValidPrompt(request.NegativePrompt))
            throw new ArgumentException("Image generation requires both positive and negative prompts, each 1–4000 Unicode characters.");
        if (request.Mode is not ("txt2img" or "img2img"))
            throw new ArgumentException("Image generation mode must be txt2img or img2img.");
        if (request.Mode == "txt2img" && (request.SourceImagePath is not null || request.SourceImageBase64 is not null))
            throw new ArgumentException("txt2img does not accept source_image or use ControlNet. Use img2img to transform an image.");
        if (request.SourceImagePath is { } path && (string.IsNullOrWhiteSpace(path)
            || path.Length > FileTools.MaxPathLength || Path.IsPathRooted(path)
            || path.Split('/', '\\').Any(part => part == "..") || path.Any(char.IsControl)))
            throw new ArgumentException("source_image must be a workspace-relative file path without parent traversal.");
        if (request.SourceImageBase64 is { } source && (source.Length == 0
            || source.Length > MaxSourceImageBase64Characters))
            throw new ArgumentException("Source image exceeds the 6 MiB file / 8 MiB base64 limit or is empty.");
        if (request.Mode == "img2img" && request.SourceImageBase64 is null
            && (requireResolvedSource || request.SourceImagePath is null))
            throw new ArgumentException("img2img requires source_image: a workspace-relative PNG file.");
        if (requireResolvedSource && request.SourceImagePath is not null && request.SourceImageBase64 is null)
            throw new ArgumentException("Source image has not been read from the workspace.");
        return request;
    }

    internal static bool ValidDimension(int? value) => value == ImageSize;
    internal static bool ValidPrompt(string? value) => !string.IsNullOrWhiteSpace(value)
        && value.Length <= MaxPromptCharacters * 2 && value == value.Trim()
        && value.EnumerateRunes().Count() <= MaxPromptCharacters;

    internal static ProviderGeneratedImage Validate(ProviderGeneratedImage? image)
    {
        if (image is null || image.Content is not { Length: > 0 and <= MaxImageBytes }
            || image.MediaType is not ("image/png" or "image/jpeg" or "image/webp")
            || !ValidDimension(image.Width) || !ValidDimension(image.Height)
            || image.Seed is < 0)
            throw new ProviderProtocolException("Image provider returned an invalid or oversized image result.");
        return image;
    }
}

internal sealed class ProviderImageGenerationService(
    IProviderRegistryReader registry, ProviderAdapterCatalog adapters)
{
    internal async Task<ProviderGeneratedImage> GenerateAsync(
        Guid ownerUserId, ProviderImageGenerationRequest request, CancellationToken cancellationToken)
    {
        if (ownerUserId == Guid.Empty) throw new ArgumentException("Owner user ID is required.", nameof(ownerUserId));
        ProviderImageGenerationContract.Validate(request);
        var provider = await registry.GetDefaultImageGenerationAsync(ownerUserId, cancellationToken);
        if (provider is null || !provider.Enabled
            || !adapters.TryResolveCapability<IProviderImageGenerationCapability>(provider.Type, out var capability))
            throw new ProviderUnavailableException("Configure an enabled image-generation default provider in Settings first.");
        var image = ProviderImageGenerationContract.Validate(await capability!.GenerateAsync(provider, request, cancellationToken));
        cancellationToken.ThrowIfCancellationRequested();
        // Sanitize before any workspace file, attachment, hash, or channel sees image bytes.
        return GeneratedImageSanitizer.Sanitize(image);
    }
}

internal static class ImageGenerateTool
{
    internal const string Name = "image_generate";
    internal static readonly HarnessToolDefinition ToolDefinition = new(
        Name,
        "Use image_generate for image requests, not scripts/direct API calls unless explicitly requested. One 1024x1024 image, random seed; reuse A1111 tuning, never its previous prompts/source. Default txt2img creates a new image; img2img requires source_image. No inpainting. Supply BOTH prompts. Auto-attaches to next assistant message; do not attach_file again. Cancellation may leave generation running; do not blindly retry.",
        JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = new
            {
                prompt = new
                {
                    type = "string",
                    minLength = 1,
                    maxLength = ProviderImageGenerationContract.MaxPromptCharacters,
                    description = "Describe desired subject, action, setting, composition, lighting and style with concise visual phrases. Put exclusions in negative_prompt."
                },
                negative_prompt = new
                {
                    type = "string",
                    minLength = 1,
                    maxLength = ProviderImageGenerationContract.MaxPromptCharacters,
                    description = "List unwanted features or artifacts as concise terms, e.g. blurry, watermark, cropped subject. Avoid negations like 'no blur' and terms that contradict the positive prompt."
                },
                mode = new
                {
                    type = "string",
                    @enum = new[] { "txt2img", "img2img" },
                    description = "Default txt2img for a new image. Select img2img to transform an explicit source image."
                },
                source_image = new
                {
                    type = "string",
                    minLength = 1,
                    maxLength = FileTools.MaxPathLength,
                    description = "Workspace-relative PNG file, at most 6 MiB. Only for img2img (required); also supplies its inherited enabled ControlNet units. txt2img always disables ControlNet. Never send image bytes in arguments."
                }
            },
            required = new[] { "prompt", "negative_prompt" },
            additionalProperties = false
        }));

    internal static bool TryParseArguments(string json, out ProviderImageGenerationRequest? arguments, out string? error)
    {
        arguments = null;
        if (!AttachmentToolJson.TryParseObject(json, Name,
                ["prompt", "negative_prompt", "mode", "source_image"], out var document, out error))
        {
            error += " No image was generated. Use exactly prompt and negative_prompt (both required); optional fields: mode, source_image. Correct the arguments before retrying.";
            return false;
        }
        using (document)
        {
            var root = document.RootElement;
            if (!AttachmentToolJson.TryRequiredString(root, Name, "prompt",
                    ProviderImageGenerationContract.MaxPromptCharacters * 2, true, out var prompt, out error)) return false;
            if (!AttachmentToolJson.TryRequiredString(root, Name, "negative_prompt",
                    ProviderImageGenerationContract.MaxPromptCharacters * 2, true, out var negativePrompt, out error)) return false;
            if (!ProviderImageGenerationContract.ValidPrompt(prompt)
                || !ProviderImageGenerationContract.ValidPrompt(negativePrompt))
            {
                error = $"Image prompts must contain 1–{ProviderImageGenerationContract.MaxPromptCharacters} Unicode characters.";
                return false;
            }
            string? mode = "txt2img", sourceImage = null;
            if (root.TryGetProperty("mode", out _) && !AttachmentToolJson.TryRequiredString(root, Name,
                "mode", 7, false, out mode, out error)) return false;
            if (root.TryGetProperty("source_image", out _) && !AttachmentToolJson.TryRequiredString(root, Name,
                "source_image", FileTools.MaxPathLength, false, out sourceImage, out error)) return false;
            var request = new ProviderImageGenerationRequest(prompt!, negativePrompt!, mode!, sourceImage);
            try { ProviderImageGenerationContract.Validate(request, requireResolvedSource: false); }
            catch (ArgumentException exception) { error = exception.Message; return false; }
            arguments = request;
            return true;
        }
    }
}
