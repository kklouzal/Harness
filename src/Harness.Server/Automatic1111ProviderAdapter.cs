using System.Text.Json;
using System.Text.Json.Nodes;

internal sealed class Automatic1111ProviderAdapter(Automatic1111Transport transport) :
    IProviderPlugin, IProviderImageGenerationCapability, IProviderVideoGenerationCapability, IProviderModelCatalogCapability,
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

    public Task<ProviderGeneratedImage> UpscaleAsync(ProviderConfig provider,
        ProviderImageUpscaleRequest request, CancellationToken cancellationToken) =>
        GenerationProviderFailures.InvokeAsync(
            () => transport.UpscaleAsync(provider, request, cancellationToken), provider, FailureWording, cancellationToken);

    public Task<ProviderVideoJob> StartVideoAsync(ProviderConfig provider, ProviderVideoRequest request, CancellationToken cancellationToken) =>
        GenerationProviderFailures.InvokeAsync(
            () => transport.StartVideoAsync(provider, request, cancellationToken), provider, VideoFailureWording, cancellationToken);

    public Task FollowVideoAsync(ProviderConfig provider, ProviderVideoJob job, Action<ProviderVideoProgress>? progress, CancellationToken cancellationToken) =>
        GenerationProviderFailures.InvokeAsync(async () =>
        {
            await transport.FollowVideoAsync(provider, job, progress, cancellationToken);
            return true;
        }, provider, VideoFailureWording, cancellationToken);

    public Task<byte[]> ReadVideoAsync(ProviderConfig provider, ProviderVideoJob job, Func<long, Task> hold, CancellationToken cancellationToken) =>
        GenerationProviderFailures.InvokeAsync(
            () => transport.ReadVideoAsync(provider, job, hold, cancellationToken), provider, VideoReadFailureWording, cancellationToken);

    private static readonly GenerationFailureWording VideoFailureWording = new("Video server", "no video was made",
        static provider => $"The video server did not answer within {GenerationProviderFailures.Seconds(provider)} s. No video was made.",
        "The connection to the video server broke. No video was made.");

    private static readonly GenerationFailureWording VideoReadFailureWording = new("Video server", "no video was saved",
        static _ => "The video was made, but its server stopped sending the file. No video was saved.",
        "The video was made, but the connection broke while its file was sent. No video was saved.");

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

internal readonly record struct RunSeeds(long Seed, long Subseed);

internal sealed partial class Automatic1111Transport(IHttpClientFactory httpClientFactory, ILogger<Automatic1111Transport>? logger = null, TimeProvider? time = null)
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    internal const string HttpClientName = "automatic1111";
    // One image; A1111 may echo the request (including ControlNet assets) alongside it.
    internal const int MaxResponseBytes = MaxEncodedImageCharacters + MaxSnapshotBytes + 512 * 1024;
    private const int MaxEncodedImageCharacters = (ProviderImageGenerationContract.MaxImageBytes + 2) / 3 * 4;
    private const int MaxCatalogBytes = 1024 * 1024;
    internal const int MaxSnapshotBytes = 40 * 1024 * 1024;
    // The source picture, its mask and a copy of the source per enabled ControlNet unit, in base64.
    internal const int MaxEncodedInputCharacters = 64 * 1024 * 1024;
    private const int MaxOwnRuns = 64;
    // A settings-only snapshot is a few KiB; a larger one is used but not kept.
    private const int MaxRememberedSnapshotBytes = 1024 * 1024;
    private readonly Lock _ownRunsLock = new();
    private readonly Queue<(Guid Provider, RunSeeds Seeds, JsonElement Snapshot)> _ownRuns = new();

    // The server records every run as its last generation, Harness's own too, and an edit runs without the high-resolution
    // pass and ControlNet units the user tuned. So each own run is remembered by its seeds with the settings it started from;
    // when the server returns such a run, those settings are used again and only a run of the user's changes them. The subseed,
    // which has no effect at strength 0, tells a run the user made with the seed of one of Harness's pictures from that one.
    private JsonElement UserSettings(Guid provider, JsonElement snapshot)
    {
        if (snapshot.ValueKind != JsonValueKind.Object || !snapshot.TryGetProperty("settings_parameters", out var settings)
            || settings.ValueKind != JsonValueKind.Object || Number(settings, "seed") is not { } seed
            || Number(settings, "subseed") is not { } subseed) return snapshot;
        lock (_ownRunsLock)
            foreach (var run in _ownRuns)
                if (run.Provider == provider && run.Seeds == new RunSeeds(seed, subseed)) return run.Snapshot;
        return snapshot;

        static long? Number(JsonElement settings, string name) =>
            settings.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number) ? number : null;
    }

    private void RememberOwnRun(Guid provider, RunSeeds seeds, JsonElement snapshot)
    {
        if (System.Runtime.InteropServices.JsonMarshal.GetRawUtf8Value(snapshot).Length > MaxRememberedSnapshotBytes) return;
        snapshot = snapshot.Clone();
        lock (_ownRunsLock)
        {
            if (_ownRuns.Count == MaxOwnRuns) _ownRuns.Dequeue();
            _ownRuns.Enqueue((provider, seeds, snapshot));
        }
    }

    internal async Task<ProviderGeneratedImage> GenerateAsync(ProviderConfig provider,
        ProviderImageGenerationRequest input, CancellationToken cancellationToken)
    {
        ProviderImageGenerationContract.Validate(input);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(provider.RequestTimeout);
        using var snapshotRequest = new HttpRequestMessage(HttpMethod.Get,
            new Uri(provider.RequireBaseUrl(), "sdapi/v1/generation/last?settings_only=true"));
        using var snapshot = await SendAsync(provider, snapshotRequest, MaxSnapshotBytes, timeout.Token);
        var settings = UserSettings(provider.Id, snapshot.RootElement);
        // The seeds A1111 would draw for -1, drawn here to recognize the run afterwards even if its answer is lost.
        var seeds = new RunSeeds(Random.Shared.NextInt64(uint.MaxValue), Random.Shared.NextInt64(uint.MaxValue));
        var payload = PrepareReplay(settings, input, seeds);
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
            new Uri(provider.RequireBaseUrl(), input.Edit is null ? "sdapi/v1/txt2img" : "sdapi/v1/img2img"))
        {
            // The default encoder escapes base64's '+', which takes a buffer of 12 bytes for each character of a picture.
            Content = JsonContent.Create(payload, options: ModelInputJson.Options)
        };
        RememberOwnRun(provider.Id, seeds, settings);
        using var document = await SendAsync(provider, request, MaxResponseBytes, timeout.Token);
        ValidatePromptEcho(document.RootElement, input with { Prompt = payload["prompt"]!.GetValue<string>() });
        return ParseImage(document.RootElement, input);
    }

    /// <summary>One run of the server's upscaler, which leaves the last generation and its settings alone.</summary>
    internal async Task<ProviderGeneratedImage> UpscaleAsync(ProviderConfig provider,
        ProviderImageUpscaleRequest input, CancellationToken cancellationToken)
    {
        ProviderImageGenerationContract.Validate(input);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(provider.RequestTimeout);
        using var catalogRequest = new HttpRequestMessage(HttpMethod.Get, new Uri(provider.RequireBaseUrl(), "sdapi/v1/upscalers"));
        using var catalog = await SendAsync(provider, catalogRequest, MaxCatalogBytes, timeout.Token);
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(provider.RequireBaseUrl(), "sdapi/v1/extra-single-image"))
        {
            Content = JsonContent.Create(new
            {
                image = Convert.ToBase64String(input.Source.Content),
                resize_mode = 0,
                upscaling_resize = input.Scale,
                upscaler_1 = ChooseUpscaler(catalog.RootElement, input.Drawing)
            }, options: ModelInputJson.Options)
        };
        using var document = await SendAsync(provider, request, MaxResponseBytes, timeout.Token);
        if (document.RootElement.ValueKind != JsonValueKind.Object || !document.RootElement.TryGetProperty("image", out var image))
            throw new ProviderProtocolException("Image provider returned no enlarged image.");
        // A1111 rounds each enlarged side down to a multiple of 8.
        return Decode(image, (input.Source.Width * input.Scale / 8 * 8, input.Source.Height * input.Scale / 8 * 8), null);
    }

    // The ESRGAN family takes seconds; transformer upscalers (SwinIR, DAT) took five times as long without a visible gain.
    internal static string ChooseUpscaler(JsonElement catalog, bool drawing)
    {
        if (catalog.ValueKind != JsonValueKind.Array || catalog.GetArrayLength() > 1000)
            throw new ProviderProtocolException("Image provider returned an invalid upscaler catalog.");
        var names = catalog.EnumerateArray()
            .Select(item => item.ValueKind == JsonValueKind.Object && item.TryGetProperty("name", out var name)
                && name.ValueKind == JsonValueKind.String ? name.GetString()! : "")
            .Where(name => name.Contains("ESRGAN", StringComparison.OrdinalIgnoreCase)).ToLookup(Anime);
        return (drawing ? names[true].FirstOrDefault() : null)
            ?? names[false].FirstOrDefault(name => name == "R-ESRGAN 4x+") ?? names[false].FirstOrDefault() ?? names[true].FirstOrDefault()
            ?? throw new ProviderUnavailableException("The image server offers no ESRGAN upscaler; no image was enlarged. Resize with ImageMagick instead, or tell the user.");

        static bool Anime(string name) => name.Contains("anime", StringComparison.OrdinalIgnoreCase);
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

    internal static JsonObject PrepareReplay(JsonElement snapshot, ProviderImageGenerationRequest input, RunSeeds seeds)
    {
        try { return PrepareReplayCore(snapshot, input, seeds); }
        catch (InvalidOperationException exception) when (exception is not ProviderProtocolException)
        {
            throw new ProviderProtocolException("Image provider returned invalid last-generation snapshot text.", exception);
        }
    }

    private static JsonObject PrepareReplayCore(JsonElement snapshot, ProviderImageGenerationRequest input, RunSeeds seeds)
    {
        ValidateUniqueProperties(snapshot);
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
        // Never inherit the previous task's canvas, reference images or mask.
        foreach (var key in new[] { "init_images", "mask", "image_mask", "latent_mask", "mask_blur", "mask_blur_x", "mask_blur_y",
            "inpainting_fill", "inpaint_full_res", "inpaint_full_res_padding", "inpainting_mask_invert" })
            payload.Remove(key);
        var source = input.Edit is null ? null : Convert.ToBase64String(input.Edit.Source.Content);
        if (input.Edit is { } edit)
        {
            payload["init_images"] = new JsonArray(source);
            payload["denoising_strength"] = edit.Strength;
            payload["include_init_images"] = false;
            payload["resize_mode"] = 0; // The canvas has the source's aspect ratio, or the masked part's own cut-out.
            if (edit.Mask is not null)
            {
                payload["mask"] = Convert.ToBase64String(edit.Mask);
                payload["inpainting_mask_invert"] = edit.InvertMask ? 1 : 0;
                // Only the masked part, with 64 pixels of its surroundings, is painted on the canvas and set back into the
                // untouched picture; the blur hides the seam. The part starts from what it shows now, not from noise.
                payload["inpaint_full_res"] = true;
                payload["inpaint_full_res_padding"] = 64;
                payload["mask_blur"] = 8;
                payload["inpainting_fill"] = 1;
            }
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
        // passes use the new prompts and the requested output size.
        payload["styles"] = new JsonArray();
        payload.Remove("infotext");
        payload["hr_prompt"] = effectivePrompt;
        payload["hr_negative_prompt"] = input.NegativePrompt;
        payload["seed"] = seeds.Seed;
        payload["subseed"] = seeds.Subseed;
        payload["subseed_strength"] = 0;
        payload["seed_resize_from_h"] = 0;
        payload["seed_resize_from_w"] = 0;
        payload["width"] = input.Width;
        payload["height"] = input.Height;
        payload["firstphase_width"] = 0;
        payload["firstphase_height"] = 0;
        payload["hr_resize_x"] = input.Width;
        payload["hr_resize_y"] = input.Height;
        payload["batch_size"] = 1;
        payload["n_iter"] = 1;
        payload["send_images"] = true;
        payload["save_images"] = true;
        payload["override_settings_restore_afterwards"] = true;
        // One image comes back: no grid, and no mask pictures beside an edit.
        foreach (var key in new[] { "return_grid", "return_mask", "return_mask_composite" })
            payload["override_settings"]![key] = false;
        payload["override_settings"]!["use_old_hires_fix_width_height"] = false;
        if (payload["override_settings"]!["sd_vae"] is JsonValue selectedVae
            && selectedVae.TryGetValue<string>(out var vaeName) && vaeName is not ("Automatic" or "auto" or ""))
            // An effective VAE snapshot must win over checkpoint-side preferences.
            payload["override_settings"]!["sd_vae_overrides_per_model_preferences"] = true;
        if (source is not null)
        {
            foreach (var key in payload.Select(entry => entry.Key).Where(key => key.StartsWith("hr_", StringComparison.Ordinal)).ToArray())
                payload.Remove(key);
            payload["enable_hr"] = false;
        }
        NormalizeScripts(payload, input, source);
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

    private static void NormalizeScripts(JsonObject payload, ProviderImageGenerationRequest input, string? source)
    {
        // A ControlNet unit guides by the source picture's structure. Text has no source, and a repainted part would keep the
        // shape of what it replaces.
        var guided = input.Edit is { Mask: null };
        var encodedInput = (source?.Length ?? 0L) + (input.Edit?.Mask?.Length ?? 0L) * 4 / 3;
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
                    args[0] = payload["seed"]!.DeepClone();
                    args[2] = payload["subseed"]!.DeepClone();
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
                        args[4] = input.Width;
                        args[5] = input.Height;
                        if (source is not null)
                        {
                            // Otherwise an edit is painted on a canvas of the source's own size (keep_input_size, on by
                            // default) or of its enlarged copy (upscaler_name).
                            args[3] = false;
                            args[10] = "None";
                        }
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
                        if (!guided)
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
                            if ((encodedInput += source!.Length) > MaxEncodedInputCharacters)
                                throw new ProviderUnavailableException("The source image is too large for the saved ControlNet units, which each receive a copy. Use a smaller file; no image was generated.");
                            item["image"] = source;
                        }
                        item["inpaint_crop_input_image"] = false;
                    }
                    break;
                case "soft inpainting":
                    if (source is null)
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

    internal static ProviderGeneratedImage ParseImage(JsonElement root, ProviderImageGenerationRequest input)
    {
        try { return ParseImageCore(root, input); }
        catch (InvalidOperationException exception) when (exception is not ProviderProtocolException)
        {
            throw new ProviderProtocolException("Image provider returned invalid image or metadata text.", exception);
        }
    }

    private static ProviderGeneratedImage ParseImageCore(JsonElement root, ProviderImageGenerationRequest input)
    {
        ValidateUniqueProperties(root);
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("images", out var images)
            || images.ValueKind != JsonValueKind.Array)
            throw new ProviderProtocolException("Image provider returned an invalid images array.");
        if (images.GetArrayLength() != 1)
            throw new ProviderProtocolException($"Image provider must return exactly one image; returned {images.GetArrayLength()}. Generation may have completed remotely; do not automatically retry.");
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
                CheckDimension(metadata, "width", input.Width);
                CheckDimension(metadata, "height", input.Height);
                // A mask without anything to repaint makes A1111 repaint the whole picture instead.
                if (input.Edit?.Mask is not null && metadata.TryGetProperty("extra_generation_params", out var extra)
                    && extra.ValueKind == JsonValueKind.Object && !extra.TryGetProperty("Inpaint area", out _))
                    throw new ProviderProtocolException("The mask leaves nothing to repaint: white marks the part, and invert_mask swaps the two. No image was saved.");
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
        return Decode(images[0], input.Result, seed);
    }

    private static ProviderGeneratedImage Decode(JsonElement image, (int Width, int Height) size, long? seed)
    {
        if (image.ValueKind != JsonValueKind.String)
            throw new ProviderProtocolException("Image provider returned invalid image data.");
        if (System.Runtime.InteropServices.JsonMarshal.GetRawUtf8Value(image).Length > MaxEncodedImageCharacters + 2)
            throw new ProviderProtocolException("Generated image exceeded the size limit.");
        if (!image.TryGetBytesFromBase64(out var content))
            throw new ProviderProtocolException("Image provider returned invalid base64 image data.");
        // Validate accepts the three picture types only.
        return ProviderImageGenerationContract.Validate(new ProviderGeneratedImage(
            content, MediaViewTool.TryDetectMediaType(content) ?? "", size.Width, size.Height, seed));
    }

    private static void CheckDimension(JsonElement metadata, string key, int expected)
    {
        if (metadata.TryGetProperty(key, out var value)
            && (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out var actual) || actual != expected))
            throw new ProviderProtocolException("Image provider returned dimensions different from those requested.");
    }
}
