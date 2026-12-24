using System.Text.Json;

/// <summary>
/// One picture to make. Width and Height are the canvas the model paints; <see cref="Edit"/> starts from a picture
/// instead of noise.
/// </summary>
internal sealed record ProviderImageGenerationRequest(string Prompt, string NegativePrompt,
    int Width = ProviderImageGenerationContract.ImageSize, int Height = ProviderImageGenerationContract.ImageSize,
    ProviderImageEdit? Edit = null)
{
    /// <summary>The result's size: a masked edit returns the whole source picture at its own size, everything else the canvas.</summary>
    internal (int Width, int Height) Result => Edit is { Mask: not null } edit ? (edit.Source.Width, edit.Source.Height) : (Width, Height);
}

/// <param name="Strength">How far the result may depart from the source: 0 keeps it, 1 repaints it.</param>
/// <param name="Mask">A PNG of the source's size, white where the picture is repainted; null repaints all of it.</param>
/// <param name="InvertMask">Repaint what is black in the mask instead.</param>
internal sealed record ProviderImageEdit(SourceImage Source, double Strength, byte[]? Mask = null, bool InvertMask = false);

internal sealed record ProviderImageUpscaleRequest(SourceImage Source, int Scale, bool Drawing);

// Width and Height are the size the picture must have; GeneratedImageSanitizer holds its container to them.
internal sealed record ProviderGeneratedImage(byte[] Content, string MediaType, int Width, int Height, long? Seed);

internal interface IProviderImageGenerationCapability
{
    Task<ProviderGeneratedImage> GenerateAsync(
        ProviderConfig provider, ProviderImageGenerationRequest request, CancellationToken cancellationToken);

    Task<ProviderGeneratedImage> UpscaleAsync(
        ProviderConfig provider, ProviderImageUpscaleRequest request, CancellationToken cancellationToken);
}

internal static class ProviderImageGenerationContract
{
    internal const int MaxPromptCharacters = 4_000;
    // A 16-megapixel photograph as PNG.
    internal const int MaxImageBytes = 40 * 1024 * 1024;
    // The square canvas. Every other canvas has about its area, which the supported models are trained on.
    internal const int ImageSize = 1024;
    internal const int MaxSide = 8192;
    internal const int MaxPixels = 16_777_216;
    // Longer canvases repeat their subject.
    internal const int MaxCanvasRatio = 4;
    internal const double MinStrength = 0.05;

    internal static ProviderImageGenerationRequest Validate(ProviderImageGenerationRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        RequirePrompts(request.Prompt, request.NegativePrompt);
        if (request.Width is < 256 or > 2048 || request.Height is < 256 or > 2048 || request.Width % 8 != 0 || request.Height % 8 != 0)
            throw new ArgumentException("An image canvas must be 256 to 2048 pixels per side, in steps of 8.");
        if (request.Edit is { } edit && !ValidStrength(edit.Strength))
            throw new ArgumentException($"strength must be from {MinStrength} to 1.");
        return request;
    }

    internal static void RequirePrompts(string prompt, string negativePrompt)
    {
        if (!ValidPrompt(prompt) || !ValidPrompt(negativePrompt))
            throw new ArgumentException($"Image generation requires both positive and negative prompts, each 1–{MaxPromptCharacters} Unicode characters.");
    }

    internal static ProviderImageUpscaleRequest Validate(ProviderImageUpscaleRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var (width, height) = (request.Source.Width, request.Source.Height);
        if (!ValidScale(request.Scale)) throw new ArgumentException("scale must be 2, 3 or 4.");
        if (!ValidSize(width * request.Scale, height * request.Scale))
        {
            var fits = Enumerable.Range(2, 3).LastOrDefault(scale => ValidSize(width * scale, height * scale));
            throw new ArgumentException($"{width}×{height} enlarged {request.Scale} times exceeds {MaxSide} pixels per side or 16 megapixels. "
                + (fits > 0 ? $"Use scale {fits}." : "Crop the picture first, or upscale a part of it."));
        }
        return request;
    }

    internal static bool ValidScale(int scale) => scale is >= 2 and <= 4;
    internal static bool ValidStrength(double strength) => strength is >= MinStrength and <= 1;
    internal static bool ValidSize(int width, int height) =>
        width is > 0 and <= MaxSide && height is > 0 and <= MaxSide && (long)width * height <= MaxPixels;
    internal static bool ValidPrompt(string? value) => !string.IsNullOrWhiteSpace(value)
        && value.Length <= MaxPromptCharacters * 2 && value == value.Trim()
        && TextBounds.IsPersistable(value)
        && value.EnumerateRunes().Count() <= MaxPromptCharacters;

    /// <summary>
    /// The canvas for repainting a whole picture: its aspect ratio at the square canvas's area, in the steps of 8 the
    /// models need. A masked edit paints its part on the square canvas and returns the picture's own size.
    /// </summary>
    internal static (int Width, int Height) EditCanvas(int width, int height)
    {
        var ratio = (double)width / height;
        if (ratio is > MaxCanvasRatio or < 1.0 / MaxCanvasRatio)
            throw new ArgumentException($"source_image is {width}×{height}: a whole picture may be at most {MaxCanvasRatio} times as long as wide. Crop it, or edit a part with areas or mask_image.");
        return (Side(ratio), Side(1 / ratio));
        static int Side(double ratio) => (int)Math.Round(ImageSize * Math.Sqrt(ratio) / 8) * 8;
    }

    internal static ProviderGeneratedImage Validate(ProviderGeneratedImage? image)
    {
        if (image is null || image.Content is not { Length: > 0 and <= MaxImageBytes }
            || image.MediaType is not ("image/png" or "image/jpeg" or "image/webp")
            || !ValidSize(image.Width, image.Height)
            || image.Seed is < 0)
            throw new ProviderProtocolException("Image provider returned an invalid or oversized image result.");
        return image;
    }
}

internal sealed class ProviderImageGenerationService(
    IProviderRegistryReader registry, ProviderAdapterCatalog adapters)
{
    internal Task<ProviderGeneratedImage> GenerateAsync(
        Guid ownerUserId, ProviderImageGenerationRequest request, CancellationToken cancellationToken)
    {
        ProviderImageGenerationContract.Validate(request);
        return RunAsync(ownerUserId, (capability, provider) => capability.GenerateAsync(provider, request, cancellationToken), cancellationToken);
    }

    internal Task<ProviderGeneratedImage> UpscaleAsync(
        Guid ownerUserId, ProviderImageUpscaleRequest request, CancellationToken cancellationToken)
    {
        ProviderImageGenerationContract.Validate(request);
        return RunAsync(ownerUserId, (capability, provider) => capability.UpscaleAsync(provider, request, cancellationToken), cancellationToken);
    }

    private async Task<ProviderGeneratedImage> RunAsync(Guid ownerUserId,
        Func<IProviderImageGenerationCapability, ProviderConfig, Task<ProviderGeneratedImage>> run, CancellationToken cancellationToken)
    {
        if (ownerUserId == Guid.Empty) throw new ArgumentException("Owner user ID is required.", nameof(ownerUserId));
        var provider = await registry.GetDefaultImageGenerationAsync(ownerUserId, cancellationToken);
        if (provider is null || !provider.Enabled
            || !adapters.TryResolveCapability<IProviderImageGenerationCapability>(provider.Type, out var capability))
            throw new ProviderUnavailableException("No image was generated: no enabled image-generation default is configured. An Administrator sets one in Settings → Providers; tell the user.");
        var image = ProviderImageGenerationContract.Validate(await run(capability!, provider));
        cancellationToken.ThrowIfCancellationRequested();
        // Sanitize before any workspace file, attachment, hash, or channel sees image bytes.
        return GeneratedImageSanitizer.Sanitize(image);
    }
}
