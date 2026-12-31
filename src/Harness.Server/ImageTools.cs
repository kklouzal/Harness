using System.Text.Json;

/// <summary>The parsed arguments of one picture or video call; pictures are still workspace paths.</summary>
internal abstract record ImageToolArguments
{
    internal BackgroundStart Start { get; init; }
}

internal sealed record ImageGenerateArguments(string Prompt, string NegativePrompt, int Width, int Height) : ImageToolArguments;

/// <param name="Strength">Null takes <see cref="ImageEditTool.DefaultStrength"/>.</param>
/// <param name="Areas">The parts to repaint; empty with a mask picture or for the whole picture.</param>
internal sealed record ImageEditArguments(string SourceImage, string Prompt, string NegativePrompt, double? Strength,
    IReadOnlyList<ImageArea> Areas, string? MaskImage, bool InvertMask) : ImageToolArguments
{
    internal bool Masked => Areas.Count > 0 || MaskImage is not null;
}

internal sealed record ImageUpscaleArguments(string SourceImage, int Scale, bool Drawing) : ImageToolArguments;

/// <summary>What the image tools and video_generate share: names, prompts, source path and parsing.</summary>
internal static class ImageTools
{
    /// <summary>The tools whose result is one attached picture, previewed at the call.</summary>
    internal static readonly string[] Names = [ImageGenerateTool.Name, ImageEditTool.Name, ImageUpscaleTool.Name];

    internal static readonly object NegativePrompt = new
    {
        type = "string",
        minLength = 1,
        maxLength = ProviderImageGenerationContract.MaxPromptCharacters,
        description = "Unwanted terms (blur, watermark). Avoid negations and contradictions."
    };
    internal static readonly object SourceImage = new
    {
        type = "string",
        minLength = 1,
        maxLength = FileTools.MaxPathLength,
        description = "Workspace path: PNG, JPEG or WebP, at most 12 MiB and 16 megapixels."
    };

    internal static bool TryParse(string name, string json, out ImageToolArguments? arguments, out string? error)
    {
        arguments = null;
        string[] allowed = name switch
        {
            ImageGenerateTool.Name => ["prompt", "negative_prompt", "size"],
            ImageEditTool.Name => ["source_image", "prompt", "negative_prompt", "strength", "areas", "mask_image", "invert_mask"],
            VideoGenerateTool.Name => VideoGenerateTool.Fields,
            _ => ["source_image", "scale", "kind"]
        };
        if (!AttachmentToolJson.TryParseObject(json, name, [.. allowed, .. BackgroundStart.Properties], out var document, out error))
        {
            error += $" {(name == VideoGenerateTool.Name ? ProviderVideoContract.Nothing : "No image was generated.")} {Usage(name)} Correct the arguments before retrying.";
            return false;
        }
        using (document)
        {
            try
            {
                if (!BackgroundStart.TryRead(document.RootElement, name, out var start, out error)) return false;
                ImageToolArguments parsed = name switch
                {
                    ImageGenerateTool.Name => ImageGenerateTool.Parse(document.RootElement),
                    ImageEditTool.Name => ImageEditTool.Parse(document.RootElement),
                    VideoGenerateTool.Name => VideoGenerateTool.Parse(document.RootElement),
                    _ => ImageUpscaleTool.Parse(document.RootElement)
                };
                arguments = parsed with { Start = start };
                return true;
            }
            catch (ArgumentException exception)
            {
                error = exception.Message;
                return false;
            }
        }
    }

    private static string Usage(string name) => name switch
    {
        ImageGenerateTool.Name => "Use exactly prompt and negative_prompt (both required); optional fields: size, background, yield. "
            + "image_edit starts from an existing image.",
        ImageEditTool.Name => "Required: source_image, prompt, negative_prompt; optional: strength, areas or mask_image, invert_mask, background, yield.",
        VideoGenerateTool.Name => "Required: start_image, prompt; optional: sound, end_image, duration_seconds, size, quality, model, background, yield.",
        _ => "Required: source_image; optional: scale, kind, background, yield."
    };

    /// <summary>The call as a background job lists it.</summary>
    internal static string JobCommand(string tool, ImageToolArguments arguments) => TextBounds.Truncate(arguments switch
    {
        ImageGenerateArguments generate => $"{tool}: {generate.Prompt}",
        ImageEditArguments edit => $"{tool} {edit.SourceImage}: {edit.Prompt}",
        ImageUpscaleArguments upscale => $"{tool} {upscale.SourceImage}",
        VideoGenerateArguments video => $"{tool} {video.StartImage}: {video.Prompt}",
        _ => tool
    }, SshTool.MaximumCommandLength);

    internal static (string Prompt, string Negative) Prompts(JsonElement root, string tool)
    {
        var prompt = Text(root, tool, "prompt", ProviderImageGenerationContract.MaxPromptCharacters * 2);
        var negative = Text(root, tool, "negative_prompt", ProviderImageGenerationContract.MaxPromptCharacters * 2);
        ProviderImageGenerationContract.RequirePrompts(prompt, negative);
        return (prompt, negative);
    }

    internal static string Text(JsonElement root, string tool, string property, int maximum) =>
        AttachmentToolJson.TryRequiredString(root, tool, property, maximum, true, out var value, out var error)
            ? value! : throw new ArgumentException(error);

    internal static string ImagePath(JsonElement root, string tool, string property)
    {
        var path = Text(root, tool, property, FileTools.MaxPathLength);
        if (Path.IsPathRooted(path) || path.Split('/', '\\').Any(part => part == "..") || path.Any(char.IsControl))
            throw new ArgumentException($"{property} must be a workspace-relative file path without parent traversal.");
        return path;
    }

    internal static string Choice(JsonElement root, string tool, string property, string fallback, params string[] choices)
    {
        if (!root.TryGetProperty(property, out _)) return fallback;
        var value = Text(root, tool, property, 32);
        return choices.Contains(value, StringComparer.Ordinal) ? value
            : throw new ArgumentException($"{tool} argument '{property}' must be {string.Join(", ", choices[..^1])} or {choices[^1]}.");
    }

    internal static double Number(JsonElement element, string label) =>
        element.ValueKind == JsonValueKind.Number && element.TryGetDouble(out var value) && double.IsFinite(value) ? value
            : throw new ArgumentException($"{label} must be a number.");
}

internal static class ImageGenerateTool
{
    internal const string Name = "image_generate";
    internal static readonly HarnessToolDefinition ToolDefinition = new(
        Name,
        "Create an image from text: enabled default; prompt and negative_prompt required; " +
        "not scripts/direct API calls unless requested. About 1 megapixel; auto-attaches. " +
        "Inspect with media_view (its path: the result's workspace_path). Cancelled work may run; no blind retry.",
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
                    description = "Subject/action, setting, composition, lighting, style; exclusions in negative_prompt."
                },
                negative_prompt = ImageTools.NegativePrompt,
                size = new
                {
                    type = "string",
                    @enum = new[] { "square", "portrait", "landscape" },
                    @default = "square",
                    description = "1024x1024, 832x1216 or 1216x832."
                },
                background = BackgroundStart.BackgroundSchema,
                yield = BackgroundStart.YieldSchema
            },
            required = new[] { "prompt", "negative_prompt" },
            additionalProperties = false
        }), RequiresStrictArguments: false);

    internal static ImageGenerateArguments Parse(JsonElement root)
    {
        var (prompt, negative) = ImageTools.Prompts(root, Name);
        var (width, height) = ImageTools.Choice(root, Name, "size", "square", "square", "portrait", "landscape") switch
        {
            "portrait" => (832, 1216),
            "landscape" => (1216, 832),
            _ => (ProviderImageGenerationContract.ImageSize, ProviderImageGenerationContract.ImageSize)
        };
        return new(prompt, negative, width, height);
    }
}

internal static class ImageEditTool
{
    internal const string Name = "image_edit";
    internal const int MaxAreas = 16;

    internal static readonly HarnessToolDefinition ToolDefinition = new(
        Name,
        "Repaint an existing image from a prompt: all of it (variation, other style), or with areas or mask_image only that part " +
        "(inpainting: replace, add, retouch) while the rest and the size stay as they are. Keeps the source file; auto-attaches the result. " +
        "Exact changes (crop, resize, colors, text, cut-outs): ImageMagick or Pillow with exec. Cancelled work may run; no blind retry.",
        JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = new
            {
                source_image = ImageTools.SourceImage,
                prompt = new
                {
                    type = "string",
                    minLength = 1,
                    maxLength = ProviderImageGenerationContract.MaxPromptCharacters,
                    description = "Describe the wanted picture, or what the repainted part shows; not an instruction such as \"remove\"."
                },
                negative_prompt = ImageTools.NegativePrompt,
                strength = new
                {
                    type = "number",
                    minimum = ProviderImageGenerationContract.MinStrength,
                    maximum = 1,
                    description = "Distance from the source; default 1 (new content) for a part, else 0.6. 0.3 retouches, 0.8 keeps only the layout."
                },
                areas = new
                {
                    type = "array",
                    minItems = 1,
                    maxItems = MaxAreas,
                    description = "Parts to repaint, in percent (0-100) of the image from its top left corner. Leave some room around the object.",
                    items = new
                    {
                        type = "object",
                        properties = new
                        {
                            left = new { type = "number" },
                            top = new { type = "number" },
                            right = new { type = "number" },
                            bottom = new { type = "number" }
                        },
                        required = new[] { "left", "top", "right", "bottom" },
                        additionalProperties = false
                    }
                },
                mask_image = new
                {
                    type = "string",
                    minLength = 1,
                    maxLength = FileTools.MaxPathLength,
                    description = "Instead of areas: path of a black image of the source's size, white where to repaint."
                },
                invert_mask = new
                {
                    type = "boolean",
                    @default = false,
                    description = "Repaint everything except that part (new background)."
                },
                background = BackgroundStart.BackgroundSchema,
                yield = BackgroundStart.YieldSchema
            },
            required = new[] { "source_image", "prompt", "negative_prompt" },
            additionalProperties = false
        }), RequiresStrictArguments: false);

    // Below full strength a part keeps the shape of what it shows now: it restyles the object instead of replacing it.
    internal static double DefaultStrength(bool masked) => masked ? 1 : 0.6;

    internal static ImageEditArguments Parse(JsonElement root)
    {
        var source = ImageTools.ImagePath(root, Name, "source_image");
        var (prompt, negative) = ImageTools.Prompts(root, Name);
        double? strength = root.TryGetProperty("strength", out var given) ? ImageTools.Number(given, "strength") : null;
        if (strength is { } value && !ProviderImageGenerationContract.ValidStrength(value))
            throw new ArgumentException($"strength must be from {ProviderImageGenerationContract.MinStrength} to 1.");
        var areas = root.TryGetProperty("areas", out var listed) ? Areas(listed) : [];
        var mask = root.TryGetProperty("mask_image", out _) ? ImageTools.ImagePath(root, Name, "mask_image") : null;
        var invert = root.TryGetProperty("invert_mask", out var inverted) && (inverted.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? inverted.GetBoolean() : throw new ArgumentException("invert_mask must be true or false."));
        if (areas.Count > 0 && mask is not null) throw new ArgumentException("Use either areas or mask_image, not both.");
        var arguments = new ImageEditArguments(source, prompt, negative, strength, areas, mask, invert);
        return invert && !arguments.Masked ? throw new ArgumentException("invert_mask needs areas or mask_image.") : arguments;
    }

    private static IReadOnlyList<ImageArea> Areas(JsonElement listed)
    {
        const string Shape = "areas must be 1 to 16 objects {left, top, right, bottom} in percent (0-100) of the image, left below right and top below bottom.";
        if (listed.ValueKind != JsonValueKind.Array || listed.GetArrayLength() is < 1 or > MaxAreas) throw new ArgumentException(Shape);
        var areas = new List<ImageArea>();
        foreach (var item in listed.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object || item.EnumerateObject().Count() != 4) throw new ArgumentException(Shape);
            var area = new ImageArea(Side(item, "left"), Side(item, "top"), Side(item, "right"), Side(item, "bottom"));
            areas.Add(area.IsValid ? area : throw new ArgumentException(Shape));
        }
        return areas;

        static double Side(JsonElement item, string name) => item.TryGetProperty(name, out var side)
            ? ImageTools.Number(side, $"areas: {name}") : throw new ArgumentException(Shape);
    }
}

internal static class ImageUpscaleTool
{
    internal const string Name = "image_upscale";
    internal static readonly HarnessToolDefinition ToolDefinition = new(
        Name,
        "Enlarge an image 2 to 4 times with an AI upscaler: sharper than resizing, same content, at most 16 megapixels. Auto-attaches.",
        JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = new
            {
                source_image = ImageTools.SourceImage,
                scale = new { type = "integer", minimum = 2, maximum = 4, @default = 2 },
                kind = new { type = "string", @enum = new[] { "photo", "drawing" }, @default = "photo" },
                background = BackgroundStart.BackgroundSchema,
                yield = BackgroundStart.YieldSchema
            },
            required = new[] { "source_image" },
            additionalProperties = false
        }), RequiresStrictArguments: false);

    internal static ImageUpscaleArguments Parse(JsonElement root)
    {
        var source = ImageTools.ImagePath(root, Name, "source_image");
        var scale = 2;
        if (root.TryGetProperty("scale", out var given) && (given.ValueKind != JsonValueKind.Number || !given.TryGetInt32(out scale)
            || !ProviderImageGenerationContract.ValidScale(scale))) throw new ArgumentException("scale must be 2, 3 or 4.");
        return new(source, scale, ImageTools.Choice(root, Name, "kind", "photo", "photo", "drawing") == "drawing");
    }
}
