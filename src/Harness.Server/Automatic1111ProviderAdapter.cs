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
    internal const int MaxResponseBytes = 14 * 1024 * 1024 + 512 * 1024;
    private const int MaxCatalogBytes = 1024 * 1024;
    internal const int MaxSnapshotBytes = 1024 * 1024;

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
            new Uri(provider.RequireBaseUrl(), "sdapi/v1/txt2img"))
        {
            Content = JsonContent.Create(payload)
        };
        using var document = await SendAsync(provider, request, MaxResponseBytes, timeout.Token);
        return ParseImage(document.RootElement, 1024, 1024);
    }

    internal static JsonObject PrepareReplay(JsonElement snapshot, ProviderImageGenerationRequest input)
    {
        ValidateUniqueProperties(snapshot);
        if (snapshot.ValueKind != JsonValueKind.Object
            || !snapshot.TryGetProperty("schema_version", out var version) || version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out var number) || number != 1
            || !snapshot.TryGetProperty("completed_at", out var completed) || completed.ValueKind != JsonValueKind.String
            || !completed.TryGetDateTimeOffset(out _)
            || !snapshot.TryGetProperty("generation_type", out var type) || type.ValueKind != JsonValueKind.String
            || !snapshot.TryGetProperty("replayable", out var replayable) || replayable.ValueKind is not (JsonValueKind.True or JsonValueKind.False)
            || !snapshot.TryGetProperty("limitations", out var limitations) || limitations.ValueKind != JsonValueKind.Array
            || !snapshot.TryGetProperty("parameters", out var parameters) || parameters.ValueKind != JsonValueKind.Object)
            throw new ProviderProtocolException("Image provider returned an invalid or unsupported last-generation snapshot.");
        if (type.GetString() != "txt2img" || !replayable.GetBoolean() || limitations.GetArrayLength() != 0)
            throw new ProviderUnavailableException("The last A1111 generation cannot be replayed as text-to-image. Review its replay limitations and complete a supported txt2img generation; no image was generated.");
        if (!parameters.TryGetProperty("override_settings", out var overrides) || overrides.ValueKind != JsonValueKind.Object
            || !overrides.TryGetProperty("sd_model_checkpoint", out var checkpoint) || checkpoint.ValueKind != JsonValueKind.String
            || !ProviderResultContract.ValidText(checkpoint.GetString()!, ProviderConfig.MaxModelLength)
            || !parameters.TryGetProperty("steps", out var steps) || steps.ValueKind != JsonValueKind.Number || !steps.TryGetInt32(out var stepCount) || stepCount is < 1 or > 150
            || !parameters.TryGetProperty("cfg_scale", out var cfg) || cfg.ValueKind != JsonValueKind.Number || !cfg.TryGetDouble(out var guidance) || !double.IsFinite(guidance) || guidance < 0
            || !parameters.TryGetProperty("sampler_name", out var sampler) || sampler.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(sampler.GetString()))
            throw new ProviderProtocolException("Last-generation snapshot is missing valid effective generation settings.");
        var payload = JsonNode.Parse(parameters.GetRawText())!.AsObject();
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
        NormalizeScripts(payload);
        return payload;
    }

    private static void NormalizeScripts(JsonObject payload)
    {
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
                    foreach (var unit in args)
                        if (unit is not JsonObject control || control["enabled"] is not JsonValue flag || !flag.TryGetValue<bool>(out var controlEnabled) || controlEnabled)
                            throw UnsupportedScript("ControlNet requiring source images");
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
            || images.ValueKind != JsonValueKind.Array || images.GetArrayLength() != 1
            || images[0].ValueKind != JsonValueKind.String)
            throw new ProviderProtocolException("Image provider must return exactly one image.");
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
