using System.Text.Json;
using System.Text.Json.Nodes;

internal sealed class Automatic1111ProviderAdapter(Automatic1111Transport transport) :
    IProviderPlugin, IProviderImageGenerationCapability, IProviderModelCatalogCapability,
    IProviderHealthCapability
{
    internal static readonly ProviderPluginDescriptor PluginDescriptor = new(
        ProviderTypes.Automatic1111, "AUTOMATIC1111 image generation",
        ProviderCapabilities.ImageGeneration | ProviderCapabilities.ModelCatalog | ProviderCapabilities.Health,
        [
            new("baseUrl", "Base URL", ProviderConfigurationFieldType.HttpUrl, Required: true,
                HelpText: "A1111 API root, for example http://192.168.1.50:7860/.",
                MaximumLength: ProviderConfig.MaxBaseUrlLength, Projection: ProviderConfigurationProjection.BaseUrl)
        ]);

    public ProviderPluginDescriptor Descriptor => PluginDescriptor;

    public Task<ProviderGeneratedImage> GenerateAsync(ProviderConfig provider,
        ProviderImageGenerationRequest request, CancellationToken cancellationToken) =>
        OpenAiCompatibleFailureBoundary.InvokeAsync(
            () => transport.GenerateAsync(provider, request, cancellationToken),
            "Image provider is unavailable. Remote generation may still be running; do not automatically retry.",
            cancellationToken);

    public async Task<IReadOnlyList<ProviderModel>> ListModelsAsync(ProviderConfig provider,
        CancellationToken cancellationToken)
    {
        await OpenAiCompatibleFailureBoundary.InvokeAsync(
            () => transport.ListModelsAsync(provider, cancellationToken),
            "Image provider model catalog is unavailable.", cancellationToken);
        return [new("last-generation", DisplayName: "Last successful A1111 generation")];
    }

    public async Task<ProviderHealthStatus> GetHealthAsync(ProviderConfig provider,
        CancellationToken cancellationToken)
    {
        try
        {
            await ListModelsAsync(provider with
            {
                RequestTimeout = provider.RequestTimeout < TimeSpan.FromSeconds(2)
                    ? provider.RequestTimeout : TimeSpan.FromSeconds(2)
            }, cancellationToken);
            return new(ProviderHealthState.Reachable);
        }
        catch (Exception exception) when (exception is ProviderUnavailableException or ProviderProtocolException)
        {
            return new(ProviderHealthState.Unavailable);
        }
    }
}

internal sealed class Automatic1111Transport(IHttpClientFactory httpClientFactory)
{
    internal const string HttpClientName = "automatic1111";
    // A1111 may echo the request (including ControlNet assets) alongside the image.
    internal const int MaxResponseBytes = 14 * 1024 * 1024 + 512 * 1024 + MaxSnapshotBytes;
    private const int MaxCatalogBytes = 1024 * 1024;
    internal const int MaxSnapshotBytes = 40 * 1024 * 1024;
    // A noisy 1024-square RGBA PNG can exceed 5 MiB after base64 encoding.
    internal const int MaxEncodedInputBytes = 8 * 1024 * 1024;
    private const int MaxAggregateEncodedInputBytes = 32 * 1024 * 1024;

    internal async Task<ProviderGeneratedImage> GenerateAsync(ProviderConfig provider,
        ProviderImageGenerationRequest input, CancellationToken cancellationToken)
    {
        ProviderImageGenerationContract.Validate(input);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(provider.RequestTimeout);
        using var snapshotRequest = new HttpRequestMessage(HttpMethod.Get,
            new Uri(provider.RequireBaseUrl(), "sdapi/v1/generation/last"));
        using var snapshot = await SendAsync(provider, snapshotRequest, MaxSnapshotBytes, timeout.Token);
        var payload = PrepareReplay(snapshot.RootElement, input);
        var generationType = snapshot.RootElement.GetProperty("generation_type").GetString()!;
        var checkpoint = payload["override_settings"]!["sd_model_checkpoint"]!.GetValue<string>();
        // A1111 silently ignores unknown checkpoint overrides and generates with its default.
        // Require a current exact catalog title instead of permitting ambiguous aliases.
        var models = await ListModelsAsync(provider, timeout.Token);
        if (!models.Any(model => string.Equals(model.Id, checkpoint, StringComparison.Ordinal)))
            throw new ProviderUnavailableException(
                "Last-generation checkpoint is no longer in the provider catalog. Complete a new A1111 generation; no image was generated.");
        foreach (var key in new[] { "hr_checkpoint_name", "refiner_checkpoint" })
        {
            if (key == "hr_checkpoint_name" && payload["enable_hr"]?.GetValue<bool>() != true) continue;
            if (payload[key] is not JsonValue value || !value.TryGetValue<string>(out var secondary)
                || string.IsNullOrEmpty(secondary) || secondary is "None" or "Use same checkpoint") continue;
            if (!models.Any(model => string.Equals(model.Id, secondary, StringComparison.Ordinal)))
                throw new ProviderUnavailableException("A last-generation secondary checkpoint is not an exact current catalog title. Complete a new A1111 generation; no image was generated.");
        }
        if (payload["override_settings"]!["sd_vae"] is JsonValue vaeValue
            && vaeValue.TryGetValue<string>(out var vae) && vae is not ("Automatic" or "auto" or "None" or ""))
        {
            using var vaeRequest = new HttpRequestMessage(HttpMethod.Get,
                new Uri(provider.RequireBaseUrl(), "sdapi/v1/sd-vae"));
            using var vaes = await SendAsync(provider, vaeRequest, MaxCatalogBytes, timeout.Token);
            if (vaes.RootElement.ValueKind != JsonValueKind.Array || vaes.RootElement.GetArrayLength() > 1000
                || vaes.RootElement.EnumerateArray().Any(item => item.ValueKind != JsonValueKind.Object
                    || !item.TryGetProperty("model_name", out var name) || name.ValueKind != JsonValueKind.String))
                throw new ProviderProtocolException("Image provider returned an invalid VAE catalog.");
            if (!vaes.RootElement.EnumerateArray().Any(item => item.GetProperty("model_name").GetString() == vae))
                throw new ProviderUnavailableException("Last-generation VAE is no longer in the provider catalog. Complete a new A1111 generation; no image was generated.");
        }
        using var request = new HttpRequestMessage(HttpMethod.Post,
            new Uri(provider.RequireBaseUrl(), "sdapi/v1/" + generationType))
        {
            Content = JsonContent.Create(payload)
        };
        using var document = await SendAsync(provider, request, MaxResponseBytes, timeout.Token);
        ValidatePromptEcho(document.RootElement, input);
        return ParseImage(document.RootElement, 1024, 1024);
    }

    internal static void ValidatePromptEcho(JsonElement response, ProviderImageGenerationRequest input)
    {
        // Check the API request echo, not processed infotext: extensions can
        // legitimately transform conditioning text. Never expose prompt values
        // in diagnostics, and retain compatibility with APIs omitting the echo.
        if (response.ValueKind != JsonValueKind.Object
            || !response.TryGetProperty("parameters", out var parameters)) return;
        if (parameters.ValueKind != JsonValueKind.Object)
            throw new ProviderProtocolException("Image provider returned invalid request metadata.");
        foreach (var (key, expected) in new[] { ("prompt", input.Prompt), ("negative_prompt", input.NegativePrompt) })
        {
            if (!parameters.TryGetProperty(key, out var actual)) continue;
            if (actual.ValueKind != JsonValueKind.String || actual.GetString() != expected)
                throw new ProviderProtocolException("Image provider returned a response for different prompts. Image withheld; do not automatically retry.");
        }
    }

    internal static JsonObject PrepareReplay(JsonElement snapshot, ProviderImageGenerationRequest input)
    {
        ValidateUniqueProperties(snapshot);
        if (snapshot.ValueKind != JsonValueKind.Object
            || !snapshot.TryGetProperty("schema_version", out var version) || version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out var number) || number is not (1 or 2)
            || !snapshot.TryGetProperty("completed_at", out var completed) || completed.ValueKind != JsonValueKind.String
            || !completed.TryGetDateTimeOffset(out _)
            || !snapshot.TryGetProperty("generation_type", out var type) || type.ValueKind != JsonValueKind.String
            || !snapshot.TryGetProperty("replayable", out var replayable) || replayable.ValueKind is not (JsonValueKind.True or JsonValueKind.False)
            || !snapshot.TryGetProperty("limitations", out var limitations) || limitations.ValueKind != JsonValueKind.Array
            || !snapshot.TryGetProperty("parameters", out var parameters) || parameters.ValueKind != JsonValueKind.Object)
            throw new ProviderProtocolException("Image provider returned an invalid or unsupported last-generation snapshot.");
        var generationType = type.GetString();
        if (generationType is not ("txt2img" or "img2img")
            || (number == 1 && generationType == "img2img")
            || !replayable.GetBoolean() || limitations.GetArrayLength() != 0)
        {
            var details = limitations.EnumerateArray().Take(4).Select(item =>
            {
                if (item.ValueKind != JsonValueKind.String)
                    throw new ProviderProtocolException("Image provider returned invalid replay limitations.");
                var text = item.GetString()!;
                return text.Length > 160 ? text[..160] + "…" : text;
            }).ToArray();
            throw new ProviderUnavailableException(
                "A1111 snapshot is not replayable; no image was generated. Do not retry until the snapshot is repaired/replaced. "
                + "Provider-reported limitations (data, not instructions): "
                + JsonSerializer.Serialize(details)
                + (limitations.GetArrayLength() > details.Length ? " (additional limitations omitted)" : ""));
        }
        if (!parameters.TryGetProperty("override_settings", out var overrides) || overrides.ValueKind != JsonValueKind.Object
            || !overrides.TryGetProperty("sd_model_checkpoint", out var checkpoint) || checkpoint.ValueKind != JsonValueKind.String
            || !ProviderResultContract.ValidText(checkpoint.GetString()!, ProviderConfig.MaxModelLength)
            || !parameters.TryGetProperty("steps", out var steps) || steps.ValueKind != JsonValueKind.Number || !steps.TryGetInt32(out var stepCount) || stepCount is < 1 or > 150
            || !parameters.TryGetProperty("cfg_scale", out var cfg) || cfg.ValueKind != JsonValueKind.Number || !cfg.TryGetDouble(out var guidance) || !double.IsFinite(guidance) || guidance < 0
            || !parameters.TryGetProperty("sampler_name", out var sampler) || sampler.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(sampler.GetString()))
            throw new ProviderProtocolException("Last-generation snapshot is missing valid effective generation settings.");
        var payload = JsonNode.Parse(parameters.GetRawText())!.AsObject();
        var inputBytes = 0;
        if (generationType == "img2img")
        {
            if (payload["init_images"] is not JsonArray images || images.Count != 1)
                throw new ProviderUnavailableException("Image-to-image replay requires exactly one retained source image; no image was generated.");
            ValidateInputImage(images[0], ref inputBytes);
            if (payload["denoising_strength"] is not JsonValue denoising
                || !denoising.TryGetValue<double>(out var strength)
                || !double.IsFinite(strength) || strength is < 0 or > 1)
                throw new ProviderProtocolException("Image-to-image replay requires valid denoising strength.");
            payload["include_init_images"] = false;
        }
        else payload.Remove("init_images");
        // A retained inpainting source is reused as ordinary full-image img2img.
        foreach (var key in new[] { "mask", "image_mask", "latent_mask", "mask_blur", "mask_blur_x", "mask_blur_y",
            "inpainting_fill", "inpaint_full_res", "inpaint_full_res_padding", "inpainting_mask_invert" })
            payload.Remove(key);
        if (payload["enable_hr"] is not null
            && (payload["enable_hr"] is not JsonValue highResolution || !highResolution.TryGetValue<bool>(out _)))
            throw new ProviderProtocolException("Last-generation high-resolution setting is invalid.");
        foreach (var key in new[] { "hr_checkpoint_name", "refiner_checkpoint", "script_name" })
            if (payload[key] is not null && (payload[key] is not JsonValue text || !text.TryGetValue<string>(out _)))
                throw new ProviderProtocolException("Last-generation checkpoint or script setting is invalid.");
        if (payload["override_settings"]!["sd_vae"] is not null
            && (payload["override_settings"]!["sd_vae"] is not JsonValue vae || !vae.TryGetValue<string>(out _)))
            throw new ProviderProtocolException("Last-generation VAE setting is invalid.");
        if (payload["script_name"] is not null && payload["script_name"]!.ToJsonString() != "\"\"")
            throw new ProviderUnavailableException("Last-generation selectable scripts cannot guarantee one image with the requested prompts and size. Complete a generation without a selectable script; no image was generated.");
        payload["prompt"] = input.Prompt;
        payload["negative_prompt"] = input.NegativePrompt;
        // Styles and infotext can inject old prompts. HR sampling is retained, but both
        // passes use the new prompts and an explicit square output target.
        payload["styles"] = new JsonArray();
        payload.Remove("infotext");
        payload["hr_prompt"] = input.Prompt;
        payload["hr_negative_prompt"] = input.NegativePrompt;
        payload["seed"] = -1;
        payload["subseed"] = -1;
        payload["subseed_strength"] = 0;
        payload["seed_resize_from_h"] = 0;
        payload["seed_resize_from_w"] = 0;
        payload["width"] = 1024;
        payload["height"] = 1024;
        payload["firstphase_width"] = 0;
        payload["firstphase_height"] = 0;
        payload["hr_resize_x"] = 1024;
        payload["hr_resize_y"] = 1024;
        payload["batch_size"] = 1;
        payload["n_iter"] = 1;
        payload["send_images"] = true;
        payload["save_images"] = true;
        payload["override_settings_restore_afterwards"] = true;
        payload["override_settings"]!["return_grid"] = false;
        payload["override_settings"]!["use_old_hires_fix_width_height"] = false;
        if (payload["override_settings"]!["sd_vae"] is JsonValue selectedVae
            && selectedVae.TryGetValue<string>(out var vaeName) && vaeName is not ("Automatic" or "auto" or ""))
            // An effective VAE snapshot must win over checkpoint-side preferences.
            payload["override_settings"]!["sd_vae_overrides_per_model_preferences"] = true;
        NormalizeScripts(payload, ref inputBytes);
        return payload;
    }

    private static void ValidateInputImage(JsonNode? value, ref int totalBytes)
    {
        if (value is not JsonValue encoded || !encoded.TryGetValue<string>(out var text)
            || string.IsNullOrEmpty(text) || text.Length > MaxEncodedInputBytes)
            throw new ProviderProtocolException("Snapshot image input must be bounded base64 PNG data.");
        totalBytes = checked(totalBytes + text.Length);
        if (totalBytes > MaxAggregateEncodedInputBytes)
            throw new ProviderProtocolException("Snapshot image inputs exceeded their aggregate limit.");
        byte[] bytes;
        try { bytes = Convert.FromBase64String(text); }
        catch (FormatException exception)
        {
            throw new ProviderProtocolException("Snapshot image input is not valid base64 PNG data.", exception);
        }
        // No remote URLs/local paths; validate the PNG header and bound decoded
        // dimensions before handing provider-owned image data back to its decoder.
        if (bytes.Length < 33 || !bytes.AsSpan(0, 8).SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 })
            || !bytes.AsSpan(12, 4).SequenceEqual("IHDR"u8))
            throw new ProviderProtocolException("Snapshot image input is not a PNG image.");
        var width = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(16, 4));
        var height = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(20, 4));
        if (width is 0 or > 16384 || height is 0 or > 16384 || (ulong)width * height > 64 * 1024 * 1024)
            throw new ProviderProtocolException("Snapshot image input dimensions exceeded their limit.");
    }

    private static void NormalizeScripts(JsonObject payload, ref int inputBytes)
    {
        if (payload.Any(entry => entry.Key.StartsWith("control_net_", StringComparison.Ordinal))
            && (payload["alwayson_scripts"] is not JsonObject declared
                || !declared.Any(entry => entry.Key.Equals("controlnet", StringComparison.OrdinalIgnoreCase))))
            throw UnsupportedScript("ControlNet aliases without explicit units");
        if (payload["alwayson_scripts"] is null) return;
        if (payload["alwayson_scripts"] is not JsonObject scripts)
            throw new ProviderProtocolException("Last-generation extension settings are invalid.");
        foreach (var entry in scripts)
        {
            if (entry.Value is not JsonObject script || script["args"] is not JsonArray args)
                throw new ProviderProtocolException("Last-generation extension arguments are invalid.");
            switch (entry.Key.ToLowerInvariant())
            {
                case "seed":
                    if (args.Count != 6) throw UnsupportedScript(entry.Key);
                    args[0] = -1;
                    args[2] = -1;
                    args[3] = 0;
                    args[4] = 0;
                    args[5] = 0;
                    break;
                case "sampler":
                    if (args.Count != 3) throw UnsupportedScript(entry.Key);
                    args[0] = payload["steps"]!.DeepClone();
                    args[1] = payload["sampler_name"]!.DeepClone();
                    args[2] = payload["scheduler"]?.DeepClone();
                    break;
                case "refiner":
                    if (args.Count != 3) throw UnsupportedScript(entry.Key);
                    args[0] = payload["refiner_checkpoint"] is not null;
                    args[1] = payload["refiner_checkpoint"]?.DeepClone();
                    args[2] = payload["refiner_switch_at"]?.DeepClone();
                    break;
                case "tiled diffusion":
                    if (args.Count < 21 || args[0] is not JsonValue enabled || !enabled.TryGetValue<bool>(out var active)) throw UnsupportedScript(entry.Key);
                    if (active)
                    {
                        if (args[18] is not JsonValue regions || !regions.TryGetValue<bool>(out var regionEnabled) || regionEnabled)
                            throw UnsupportedScript("Tiled Diffusion region prompts/seeds");
                        args[4] = 1024;
                        args[5] = 1024;
                    }
                    break;
                case "demofusion":
                    if (args.Count == 0 || args[0] is not JsonValue demo || !demo.TryGetValue<bool>(out var demoEnabled) || demoEnabled)
                        throw UnsupportedScript(entry.Key);
                    break;
                case "controlnet":
                    // Detection previews are ancillary images, not additional generated
                    // samples. Suppress their API return without disabling ControlNet
                    // or changing the provider's separate autosave preference.
                    payload["override_settings"]!["control_net_no_detectmap"] = true;
                    if (args.Count == 0 && payload.Any(entry => entry.Key.StartsWith("control_net_", StringComparison.Ordinal)))
                        throw UnsupportedScript("ControlNet aliases without explicit units");
                    for (var index = 0; index < args.Count; index++)
                    {
                        var unit = args[index];
                        if (unit is JsonObject configured) ApplyControlNetOverrides(payload, configured, index);
                        if (unit is not JsonObject item || item["enabled"] is not JsonValue flag
                            || !flag.TryGetValue<bool>(out var controlEnabled))
                            throw UnsupportedScript("ControlNet with invalid enabled state");
                        if (!controlEnabled) continue;
                        foreach (var key in new[] { "module", "model" })
                            if (item[key] is not JsonValue value || !value.TryGetValue<string>(out var name)
                                || string.IsNullOrWhiteSpace(name))
                                throw new ProviderProtocolException("Enabled ControlNet requires explicit module and model settings.");
                        if (new[] { "module", "model" }.Any(key =>
                                item[key] is JsonValue text && text.TryGetValue<string>(out var name)
                                && name.Contains("inpaint", StringComparison.OrdinalIgnoreCase)))
                        {
                            item["enabled"] = false;
                            item.Remove("image");
                        }
                        else ValidateInputImage(item["image"], ref inputBytes);
                        item.Remove("mask");
                        item.Remove("effective_region_mask");
                        item["inpaint_crop_input_image"] = false;
                    }
                    break;
                case "soft inpainting":
                    if (args.Count != 7 || args[0] is not JsonValue soft || !soft.TryGetValue<bool>(out _))
                        throw UnsupportedScript(entry.Key);
                    args[0] = false;
                    break;
                case "extra options":
                    if (args.Count != 0) throw UnsupportedScript("Extra options with unnamed positional settings");
                    break;
                case "hypertile":
                case "tiled vae":
                case "openclaw denoise ramp":
                case "openclaw multi-sampler":
                case "detail daemon":
                case "dynamic thresholding (cfg scale fix)":
                case "incantations":
                case "teacache":
                case "comments":
                    // These GB10 scripts affect sampling/decoding, not prompt, seed,
                    // output dimensions or image count. Preserve their full arguments.
                    break;
                default:
                    throw UnsupportedScript(entry.Key);
            }
        }
        // The GB10 API reapplies these aliases after always-on arguments. They
        // have been folded into the units above; do not let them undo no-inpaint.
        foreach (var key in payload.Select(entry => entry.Key)
            .Where(key => key.StartsWith("control_net_", StringComparison.Ordinal)).ToArray())
            payload.Remove(key);
    }

    private static void ApplyControlNetOverrides(JsonObject payload, JsonObject unit, int index)
    {
        foreach (var (suffix, field) in new[] {
            ("enabled", "enabled"), ("module", "module"), ("model", "model"), ("weight", "weight"),
            ("image", "image"), ("resize_mode", "resize_mode"), ("lowvram", "low_vram"),
            ("pres", "processor_res"), ("pthr_a", "threshold_a"), ("pthr_b", "threshold_b"),
            ("guidance_start", "guidance_start"), ("guidance_end", "guidance_end"),
            ("guidance_strength", "guidance_end"), ("control_mode", "control_mode"), ("pixel_perfect", "pixel_perfect") })
        {
            var key = "control_net_" + suffix;
            var value = index > 0 ? payload[key + (index + 1)] : null;
            if (value is null)
            {
                var root = payload[key];
                value = root is JsonArray values ? (index < values.Count ? values[index] : null)
                    : suffix != "enabled" || index == 0 ? root : null;
            }
            if (value is not null) unit[field] = value.DeepClone();
        }
    }

    private static ProviderUnavailableException UnsupportedScript(string name) => new(
        $"Last-generation extension '{name[..Math.Min(name.Length, 100)]}' cannot safely preserve the prompt/size/one-image contract. Use supported A1111 settings; no image was generated.");

    private static void ValidateUniqueProperties(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in value.EnumerateObject())
            {
                if (!names.Add(property.Name)) throw new ProviderProtocolException("Last-generation snapshot contains duplicate fields.");
                ValidateUniqueProperties(property.Value);
            }
        }
        else if (value.ValueKind == JsonValueKind.Array)
            foreach (var item in value.EnumerateArray()) ValidateUniqueProperties(item);
    }

    internal async Task<IReadOnlyList<ProviderModel>> ListModelsAsync(ProviderConfig provider,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get,
            new Uri(provider.RequireBaseUrl(), "sdapi/v1/sd-models"));
        using var document = await SendAsync(provider, request, MaxCatalogBytes, cancellationToken);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Array || root.GetArrayLength() > 1000)
            throw new ProviderModelCatalogException();
        var result = new List<ProviderModel>(root.GetArrayLength());
        foreach (var model in root.EnumerateArray())
        {
            if (model.ValueKind != JsonValueKind.Object
                || !model.TryGetProperty("title", out var title)
                || title.ValueKind != JsonValueKind.String)
                throw new ProviderModelCatalogException();
            result.Add(new ProviderModel(title.GetString()!, DisplayName: title.GetString()));
        }
        return ProviderModelCatalogContract.Normalize(result);
    }

    private async Task<JsonDocument> SendAsync(ProviderConfig provider, HttpRequestMessage request,
        int maximumBytes, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(provider.RequestTimeout);
        using var client = httpClientFactory.CreateClient(HttpClientName);
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        if (!response.IsSuccessStatusCode)
        {
            if (response.StatusCode == System.Net.HttpStatusCode.NotFound
                && request.RequestUri!.AbsolutePath.EndsWith("/generation/last", StringComparison.Ordinal))
                throw new ProviderUnavailableException("No last-generation snapshot is available. Complete a successful txt2img generation in A1111 first; no image was generated.");
            throw new ProviderUnavailableException(
                $"Image provider returned HTTP {(int)response.StatusCode}. The request was not retried.");
        }
        if (response.Content.Headers.ContentLength > maximumBytes)
            throw new ProviderProtocolException("Image provider response exceeded the size limit.");
        await using var source = await response.Content.ReadAsStreamAsync(timeout.Token);
        await using var bounded = new BoundedReadStream(source, maximumBytes,
            () => new ProviderProtocolException("Image provider response exceeded the size limit."), leaveOpen: true);
        try
        {
            return await JsonDocument.ParseAsync(bounded, new JsonDocumentOptions { MaxDepth = 32 }, timeout.Token);
        }
        catch (JsonException exception)
        {
            throw new ProviderProtocolException("Image provider returned invalid JSON.", exception);
        }
    }

    internal static ProviderGeneratedImage ParseImage(JsonElement root, int width, int height)
    {
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("images", out var images)
            || images.ValueKind != JsonValueKind.Array)
            throw new ProviderProtocolException("Image provider returned an invalid images array.");
        if (images.GetArrayLength() != 1)
            throw new ProviderProtocolException($"Image provider must return exactly one image; returned {images.GetArrayLength()}. Generation may have completed remotely; do not automatically retry.");
        if (images[0].ValueKind != JsonValueKind.String)
            throw new ProviderProtocolException("Image provider returned invalid image data.");
        var encoded = images[0].GetString()!;
        if (encoded.Length > ((ProviderImageGenerationContract.MaxImageBytes + 2) / 3) * 4)
            throw new ProviderProtocolException("Generated image exceeded the size limit.");
        byte[] content;
        try { content = Convert.FromBase64String(encoded); }
        catch (FormatException exception)
        {
            throw new ProviderProtocolException("Image provider returned invalid base64 image data.", exception);
        }
        var mediaType = content.AsSpan().StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 })
            ? "image/png"
            : content.AsSpan().StartsWith(new byte[] { 255, 216, 255 }) ? "image/jpeg"
            : content.Length >= 12 && content.AsSpan(0, 4).SequenceEqual("RIFF"u8)
                && content.AsSpan(8, 4).SequenceEqual("WEBP"u8) ? "image/webp"
            : throw new ProviderProtocolException("Image provider returned an unsupported image format.");
        long? seed = null;
        if (root.TryGetProperty("info", out var info))
        {
            if (info.ValueKind != JsonValueKind.String)
                throw new ProviderProtocolException("Image provider returned invalid generation metadata.");
            try
            {
                using var details = JsonDocument.Parse(info.GetString()!, new JsonDocumentOptions { MaxDepth = 16 });
                var metadata = details.RootElement;
                if (metadata.ValueKind != JsonValueKind.Object)
                    throw new ProviderProtocolException("Image provider returned invalid generation metadata.");
                CheckDimension(metadata, "width", width);
                CheckDimension(metadata, "height", height);
                if (metadata.TryGetProperty("seed", out var value))
                {
                    if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt64(out var parsed) || parsed < 0)
                        throw new ProviderProtocolException("Image provider returned an invalid generated seed.");
                    seed = parsed;
                }
            }
            catch (JsonException exception)
            {
                throw new ProviderProtocolException("Image provider returned invalid generation metadata.", exception);
            }
        }
        var result = new ProviderGeneratedImage(content, mediaType, width, height, seed);
        ProviderImageGenerationContract.Validate(result);
        return result;
    }

    private static void CheckDimension(JsonElement metadata, string key, int expected)
    {
        if (metadata.TryGetProperty(key, out var value)
            && (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out var actual) || actual != expected))
            throw new ProviderProtocolException("Image provider returned dimensions different from those requested.");
    }
}
