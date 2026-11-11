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
                HelpText: "A1111 API root, for example http://192.168.1.50:7860/. The server needs the customized " +
                          "GET /sdapi/v1/generation/last endpoint; a stock AUTOMATIC1111 is not enough.",
                MaximumLength: ProviderConfig.MaxBaseUrlLength, Projection: ProviderConfigurationProjection.BaseUrl)
        ]);

    public ProviderPluginDescriptor Descriptor => PluginDescriptor;

    public Task<ProviderGeneratedImage> GenerateAsync(ProviderConfig provider,
        ProviderImageGenerationRequest request, CancellationToken cancellationToken) =>
        GenerationProviderFailures.InvokeAsync(
            () => transport.GenerateAsync(provider, request, cancellationToken), provider, FailureWording, cancellationToken);

    private static readonly GenerationFailureWording FailureWording = new("Image provider", "no image was generated",
        static provider => $"Image generation exceeded the provider's {GenerationProviderFailures.Seconds(provider)} s request timeout; " +
            "the server may still finish it. Do not automatically retry.",
        "Image provider is unavailable. Remote generation may still be running; do not automatically retry.");

    public async Task<IReadOnlyList<ProviderModel>> ListModelsAsync(ProviderConfig provider,
        CancellationToken cancellationToken)
    {
        await OpenAiCompatibleFailureBoundary.InvokeAsync(
            () => transport.ListModelsAsync(provider, cancellationToken),
            "Image provider model catalog is unavailable.", cancellationToken);
        return [new("last-generation", DisplayName: "Last successful A1111 generation")];
    }

    public Task<ProviderHealthStatus> GetHealthAsync(ProviderConfig provider, CancellationToken cancellationToken) =>
        transport.GetHealthAsync(provider, cancellationToken);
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
            new Uri(provider.RequireBaseUrl(), "sdapi/v1/generation/last?settings_only=true"));
        using var snapshot = await SendAsync(provider, snapshotRequest, MaxSnapshotBytes, timeout.Token);
        var payload = PrepareReplay(snapshot.RootElement, input);
        var generationType = input.Mode;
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
        ValidatePromptEcho(document.RootElement, input with { Prompt = payload["prompt"]!.GetValue<string>() });
        return ParseImage(document.RootElement, 1024, 1024);
    }

    internal static void ValidatePromptEcho(JsonElement response, ProviderImageGenerationRequest input)
    {
        try { ValidatePromptEchoCore(response, input); }
        catch (InvalidOperationException exception) when (exception is not ProviderProtocolException)
        {
            throw new ProviderProtocolException("Image provider returned invalid request metadata text.", exception);
        }
    }

    private static void ValidatePromptEchoCore(JsonElement response, ProviderImageGenerationRequest input)
    {
        // Check the API request echo, not processed infotext: extensions can
        // legitimately transform conditioning text. Never expose prompt values
        // in diagnostics, and retain compatibility with APIs omitting the echo.
        ValidateUniqueProperties(response);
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
        try { return PrepareReplayCore(snapshot, input); }
        catch (InvalidOperationException exception) when (exception is not ProviderProtocolException)
        {
            throw new ProviderProtocolException("Image provider returned invalid last-generation snapshot text.", exception);
        }
    }

    private static JsonObject PrepareReplayCore(JsonElement snapshot, ProviderImageGenerationRequest input)
    {
        ValidateUniqueProperties(snapshot);
        if (input.Mode is not ("txt2img" or "img2img"))
            throw new ProviderProtocolException("Image generation mode must be txt2img or img2img.");
        if (snapshot.ValueKind == JsonValueKind.Object
            && snapshot.TryGetProperty("schema_version", out var legacyVersion)
            && legacyVersion.ValueKind == JsonValueKind.Number
            && legacyVersion.TryGetInt32(out var legacyNumber) && legacyNumber is 1 or 2)
            throw new ProviderUnavailableException("Complete one new A1111 generation to capture reusable settings and LoRA selections with schema 3; no image was generated.");
        if (snapshot.ValueKind != JsonValueKind.Object
            || !snapshot.TryGetProperty("schema_version", out var version) || version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out var number) || number != 3
            || !snapshot.TryGetProperty("completed_at", out var completed) || completed.ValueKind != JsonValueKind.String
            || !completed.TryGetDateTimeOffset(out _)
            || !snapshot.TryGetProperty("settings_replayable", out var replayable) || replayable.ValueKind is not (JsonValueKind.True or JsonValueKind.False)
            || !snapshot.TryGetProperty("settings_limitations", out var limitations) || limitations.ValueKind != JsonValueKind.Array
            || !snapshot.TryGetProperty("settings_parameters", out var parameters) || parameters.ValueKind != JsonValueKind.Object)
            throw new ProviderProtocolException("Image provider returned an invalid or unsupported last-generation snapshot.");
        var generationType = input.Mode;
        if (!replayable.GetBoolean() || limitations.GetArrayLength() != 0)
        {
            var details = limitations.EnumerateArray().Take(4).Select(item =>
            {
                if (item.ValueKind != JsonValueKind.String)
                    throw new ProviderProtocolException("Image provider returned invalid replay limitations.");
                var text = item.GetString()!;
                return text.Length > 160 ? text[..160] + "…" : text;
            }).ToArray();
            throw new ProviderUnavailableException(
                "A1111 settings are not reusable; no image was generated. Do not retry until the settings are repaired/replaced. "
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
        // Never inherit the previous task's canvas or reference images.
        payload.Remove("init_images");
        if (input.SourceImageBase64 is not null)
            ValidateInputImage(JsonValue.Create(input.SourceImageBase64), ref inputBytes);
        if (generationType == "img2img")
        {
            if (input.SourceImageBase64 is null)
                throw new ProviderUnavailableException("img2img requires an explicit source_image; the previous A1111 input is never reused. No image was generated.");
            payload["init_images"] = new JsonArray(input.SourceImageBase64);
            payload["denoising_strength"] ??= 0.75;
            if (payload["denoising_strength"] is not JsonValue denoising
                || !denoising.TryGetValue<double>(out var strength)
                || !double.IsFinite(strength) || strength is < 0 or > 1)
                throw new ProviderProtocolException("Image-to-image replay requires valid denoising strength.");
            payload["include_init_images"] = false;
        }
        else
        {
            foreach (var key in new[] { "resize_mode", "image_cfg_scale", "initial_noise_multiplier" })
                payload.Remove(key);
            // High-resolution txt2img has its own denoising pass; preserve its
            // tuning even though ordinary txt2img has no source-image denoise.
            if (payload["enable_hr"] is not JsonValue hr || !hr.TryGetValue<bool>(out var enabledHr) || !enabledHr)
                payload.Remove("denoising_strength");
        }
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
        var effectivePrompt = ComposeLoraPrompt(snapshot, input.Prompt);
        payload["prompt"] = effectivePrompt;
        payload["negative_prompt"] = input.NegativePrompt;
        // Styles and infotext can inject old prompts. HR sampling is retained, but both
        // passes use the new prompts and an explicit square output target.
        payload["styles"] = new JsonArray();
        payload.Remove("infotext");
        payload["hr_prompt"] = effectivePrompt;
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
        if (generationType == "img2img")
        {
            foreach (var key in payload.Select(entry => entry.Key).Where(key => key.StartsWith("hr_", StringComparison.Ordinal)).ToArray())
                payload.Remove(key);
            payload["enable_hr"] = false;
        }
        if (generationType == "txt2img" && input.SourceImageBase64 is not null)
            throw new ProviderUnavailableException("txt2img does not accept source_image or use ControlNet. Use img2img to transform that image; no image was generated.");
        NormalizeScripts(payload, input.SourceImageBase64, generationType == "img2img", ref inputBytes);
        return payload;
    }

    private static string ComposeLoraPrompt(JsonElement snapshot, string prompt)
    {
        if (!snapshot.TryGetProperty("lora_tags", out var tags) || tags.ValueKind != JsonValueKind.Array || tags.GetArrayLength() > 32)
            throw new ProviderProtocolException("A1111 settings must contain bounded LoRA selections.");
        var selected = new List<string>();
        foreach (var tag in tags.EnumerateArray())
        {
            if (tag.ValueKind != JsonValueKind.String || tag.GetString() is not { Length: > 0 and <= 256 } text)
                throw new ProviderProtocolException("A1111 returned invalid LoRA selections.");
            if (!IsSupportedLoraTag(text))
                throw new ProviderProtocolException("A1111 returned invalid LoRA selections.");
            selected.Add(text);
        }
        return selected.Count == 0 ? prompt : string.Join(' ', selected) + " " + prompt;
    }

    internal static bool IsSupportedLoraTag(string tag)
    {
        if (tag.Length is < 8 or > 256 || !tag.StartsWith("<lora:", StringComparison.OrdinalIgnoreCase)
            || !tag.EndsWith('>')) return false;
        var fields = tag[6..^1].Split(':');
        if (string.IsNullOrWhiteSpace(fields[0]) || fields[0].Contains('=')) return false;
        if (fields.Any(field => field.Any(character => char.IsControl(character) || character is '<' or '>'))) return false;
        var positional = 0;
        var named = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in fields.Skip(1))
        {
            var equals = field.IndexOf('=');
            var value = field;
            bool dimension;
            if (equals >= 0)
            {
                var key = field[..equals];
                if (key is not ("te" or "unet" or "dyn") || !named.Add(key)) return false;
                dimension = key == "dyn";
                value = field[(equals + 1)..];
            }
            else
            {
                if (++positional > 3) return false;
                dimension = positional == 3;
            }
            if (dimension)
            {
                if (!System.Numerics.BigInteger.TryParse(value, System.Globalization.NumberStyles.Integer,
                    System.Globalization.CultureInfo.InvariantCulture, out _)) return false;
            }
            else if (!double.TryParse(value, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var weight) || !double.IsFinite(weight)) return false;
        }
        return true;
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

    private static void NormalizeScripts(JsonObject payload, string? sourceImage, bool allowControlNet, ref int inputBytes)
    {
        if (payload.Any(entry => entry.Key.StartsWith("control_net_", StringComparison.Ordinal))
            && (payload["alwayson_scripts"] is not JsonObject declared
                || !declared.Any(entry => entry.Key.Equals("controlnet", StringComparison.OrdinalIgnoreCase))))
            throw UnsupportedScript("ControlNet aliases without explicit units");
        if (payload["alwayson_scripts"] is null) return;
        if (payload["alwayson_scripts"] is not JsonObject scripts)
            throw new ProviderProtocolException("Last-generation extension settings are invalid.");
        foreach (var entry in scripts.ToArray())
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
                        item.Remove("image");
                        item.Remove("mask");
                        item.Remove("effective_region_mask");
                        if (!allowControlNet)
                        {
                            item["enabled"] = false;
                            continue;
                        }
                        if (!controlEnabled) continue;
                        if (item["input_mode"] is not null && (item["input_mode"] is not JsonValue inputMode
                            || !inputMode.TryGetValue<string>(out var mode) || mode != "simple"))
                            throw UnsupportedScript("ControlNet batch/merge input modes");
                        item["input_mode"] = "simple";
                        foreach (var key in new[] { "module", "model" })
                            if (item[key] is not JsonValue value || !value.TryGetValue<string>(out var name)
                                || string.IsNullOrWhiteSpace(name))
                                throw new ProviderProtocolException("Enabled ControlNet requires explicit module and model settings.");
                        if (new[] { "module", "model" }.Any(key =>
                                item[key] is JsonValue text && text.TryGetValue<string>(out var name)
                                && name.Contains("inpaint", StringComparison.OrdinalIgnoreCase)))
                        {
                            item["enabled"] = false;
                        }
                        else
                        {
                            if (sourceImage is null)
                                throw new ProviderUnavailableException("Saved ControlNet settings require an explicit source_image reference. Supply one or disable ControlNet in A1111 and capture new settings; no image was generated.");
                            item["image"] = sourceImage;
                            ValidateInputImage(item["image"], ref inputBytes);
                        }
                        item["inpaint_crop_input_image"] = false;
                    }
                    break;
                case "soft inpainting":
                    if (!allowControlNet)
                    {
                        // This script only exists in the img2img runner. Even
                        // disabled arguments cause txt2img to reject the request.
                        scripts.Remove(entry.Key);
                        break;
                    }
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
                    // These GB10 scripts affect sampling/decoding, not prompt, seed,
                    // output dimensions or image count. Preserve their full arguments.
                    break;
                case "comments":
                    if (args.Count != 0) throw UnsupportedScript(entry.Key);
                    // Parameterless always-on scripts run automatically. They
                    // need no API entry (or UI-assigned API name) to execute.
                    scripts.Remove(entry.Key);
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
        try { return await ListModelsCoreAsync(provider, cancellationToken); }
        catch (InvalidOperationException exception) when (exception is not ProviderProtocolException)
        {
            throw new ProviderProtocolException("Image provider returned invalid model catalog text.", exception);
        }
    }

    private static readonly TimeSpan HealthTimeout = TimeSpan.FromSeconds(2);
    private const string HealthRequest = "GET /sdapi/v1/sd-models";

    /// <summary>
    /// The checkpoint list, read within two seconds: an address that answers it as A1111 does is reachable. It does not
    /// show whether the customized snapshot endpoint exists (a stock server passes; the first generation says so).
    /// <see cref="ProviderHealthStatus.Detail"/> is fixed wording and the HTTP status only.
    /// </summary>
    internal async Task<ProviderHealthStatus> GetHealthAsync(ProviderConfig provider, CancellationToken cancellationToken)
    {
        var limit = provider.RequestTimeout < HealthTimeout ? provider.RequestTimeout : HealthTimeout;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(limit);
            using var request = ProviderHttp.Request(provider, HttpMethod.Get, new Uri(provider.RequireBaseUrl(), "sdapi/v1/sd-models"));
            using var client = httpClientFactory.CreateClient(HttpClientName);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (!response.IsSuccessStatusCode)
                return ProviderStatusProbe.GenerationServerRefused(HealthRequest, response.StatusCode,
                    response.StatusCode == System.Net.HttpStatusCode.NotFound
                        ? "The address answers but has no AUTOMATIC1111 API: check the Base URL and that the server runs with its API enabled (--api)."
                        : "Check the Base URL and the server's own log.");
            using var document = await ReadJsonAsync(response, MaxCatalogBytes, timeout.Token);
            ParseModels(document.RootElement);
            return new(ProviderHealthState.Reachable);
        }
        catch (ProviderCredentialUnavailableException unusable)
        {
            return ProviderStatusProbe.CredentialUnreadable(unusable);
        }
        catch (HttpRequestException unreached)
        {
            return ProviderStatusProbe.Unreached(unreached);
        }
        catch (Exception exception) when (
            exception is TimeoutException or IOException
            || (exception is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            return ProviderStatusProbe.Unanswered(HealthRequest, limit);
        }
        // An answer that is not a checkpoint list (ProviderModelCatalogException included).
        catch (Exception exception) when (exception is ProviderProtocolException or ProviderUnavailableException or InvalidOperationException)
        {
            return new(ProviderHealthState.Unavailable,
                $"The server answered {HealthRequest}, but not with an AUTOMATIC1111 checkpoint list. Check that the Base URL is the A1111 server's API root.");
        }
    }

    private async Task<IReadOnlyList<ProviderModel>> ListModelsCoreAsync(ProviderConfig provider,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get,
            new Uri(provider.RequireBaseUrl(), "sdapi/v1/sd-models"));
        using var document = await SendAsync(provider, request, MaxCatalogBytes, cancellationToken);
        return ParseModels(document.RootElement);
    }

    private static IReadOnlyList<ProviderModel> ParseModels(JsonElement root)
    {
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
        // Every A1111 request passes here: name its provider so its credential applies (ProviderHttp).
        request.Options.Set(ProviderHttp.ProviderIdOption, provider.Id);
        using var client = httpClientFactory.CreateClient(HttpClientName);
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        if (!response.IsSuccessStatusCode)
        {
            if (response.StatusCode == System.Net.HttpStatusCode.NotFound
                && request.RequestUri!.AbsolutePath.EndsWith("/generation/last", StringComparison.Ordinal))
                throw new ProviderUnavailableException(
                    "No last-generation snapshot is available (HTTP 404). Complete a successful txt2img generation in A1111 first; " +
                    "if that does not help, the server lacks the customized /sdapi/v1/generation/last endpoint or the provider's base URL is wrong. No image was generated.");
            throw new ProviderUnavailableException(
                $"Image provider returned HTTP {(int)response.StatusCode}. The request was not retried." +
                (response.StatusCode == System.Net.HttpStatusCode.UnprocessableEntity
                    ? await ValidationFailureDetailsAsync(response.Content, timeout.Token)
                    : GenerationProviderFailures.StatusHint(response.StatusCode)));
        }
        return await ReadJsonAsync(response, maximumBytes, timeout.Token);
    }

    private static async Task<JsonDocument> ReadJsonAsync(HttpResponseMessage response, int maximumBytes, CancellationToken token)
    {
        if (response.Content.Headers.ContentLength > maximumBytes)
            throw new ProviderProtocolException("Image provider response exceeded the size limit.");
        await using var source = await response.Content.ReadAsStreamAsync(token);
        await using var bounded = new BoundedReadStream(source, maximumBytes,
            () => new ProviderProtocolException("Image provider response exceeded the size limit."), leaveOpen: true);
        try
        {
            var document = await JsonDocument.ParseAsync(bounded, new JsonDocumentOptions { MaxDepth = 32 }, token);
            try { ValidateUniqueProperties(document.RootElement); return document; }
            catch { document.Dispose(); throw; }
        }
        catch (JsonException exception)
        {
            throw new ProviderProtocolException("Image provider returned invalid JSON.", exception);
        }
        catch (InvalidOperationException exception) when (exception is not ProviderProtocolException)
        {
            throw new ProviderProtocolException("Image provider returned invalid JSON field names.", exception);
        }
    }

    private static async Task<string> ValidationFailureDetailsAsync(HttpContent content, CancellationToken token)
    {
        const int limit = 64 * 1024;
        if (content.Headers.ContentLength > limit) return " Validation details exceeded the diagnostic limit.";
        await using var stream = await content.ReadAsStreamAsync(token);
        await using var bounded = new BoundedReadStream(stream, limit,
            () => new ProviderProtocolException("Validation details exceeded the diagnostic limit."), leaveOpen: true);
        try
        {
            using var document = await JsonDocument.ParseAsync(bounded, new JsonDocumentOptions { MaxDepth = 16 }, token);
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("detail", out var detail)) return "";
            if (detail.ValueKind == JsonValueKind.String)
            {
                foreach (var script in new[] { "Soft Inpainting", "Comments" })
                    if (detail.GetString() == $"Script '{script}' not found")
                        return $" A1111 does not expose the {script} script for this operation.";
                return ""; // Arbitrary provider text may echo prompts or other input.
            }
            if (detail.ValueKind != JsonValueKind.Array) return "";
            var paths = new List<string>();
            foreach (var item in detail.EnumerateArray().Take(8))
            {
                if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("loc", out var location)
                    || location.ValueKind != JsonValueKind.Array || location.GetArrayLength() > 8) continue;
                var parts = new List<string>();
                foreach (var segment in location.EnumerateArray())
                {
                    var value = segment.ValueKind == JsonValueKind.String ? segment.GetString() : null;
                    if (value is { Length: > 0 and <= 64 } && value.All(c => char.IsAsciiLetterOrDigit(c) || c == '_')) parts.Add(value);
                    else if (segment.ValueKind == JsonValueKind.Number && segment.TryGetInt32(out var index)
                        && index is >= 0 and <= 1000) parts.Add(index.ToString(System.Globalization.CultureInfo.InvariantCulture));
                    else { parts.Clear(); break; }
                }
                if (parts.Count > 0) paths.Add(string.Join('.', parts));
            }
            return paths.Count == 0 ? "" : " Invalid request fields: " + string.Join(", ", paths.Distinct()) + ".";
        }
        catch (JsonException) { return " Validation details were not valid JSON."; }
        catch (ProviderProtocolException) { return " Validation details exceeded the diagnostic limit."; }
        catch (InvalidOperationException) { return " Validation details contained invalid text."; }
    }

    internal static ProviderGeneratedImage ParseImage(JsonElement root, int width, int height)
    {
        try { return ParseImageCore(root, width, height); }
        catch (InvalidOperationException exception) when (exception is not ProviderProtocolException)
        {
            throw new ProviderProtocolException("Image provider returned invalid image or metadata text.", exception);
        }
    }

    private static ProviderGeneratedImage ParseImageCore(JsonElement root, int width, int height)
    {
        ValidateUniqueProperties(root);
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
                ValidateUniqueProperties(metadata);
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
