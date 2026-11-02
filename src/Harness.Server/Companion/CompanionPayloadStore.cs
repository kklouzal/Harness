using System.Text.Json;
using System.Text.Json.Serialization;

internal sealed record CompanionPayloadEntry(
    [property: JsonPropertyName("platform")] string Platform,
    [property: JsonPropertyName("arch")] string Arch,
    [property: JsonPropertyName("file")] string File,
    [property: JsonPropertyName("setup_file_name")] string SetupFileName,
    [property: JsonPropertyName("format")] string Format,
    [property: JsonPropertyName("sha256")] string Sha256,
    [property: JsonPropertyName("size")] long Size,
    [property: JsonPropertyName("os_minimum")] string OsMinimum,
    [property: JsonPropertyName("desktop_backends")] IReadOnlyList<string> DesktopBackends,
    [property: JsonPropertyName("browsers")] IReadOnlyList<string> Browsers);

internal sealed record CompanionPayloadManifest(
    [property: JsonPropertyName("schema")] int Schema,
    [property: JsonPropertyName("version")] string Version,
    [property: JsonPropertyName("protocol_min")] int ProtocolMin,
    [property: JsonPropertyName("protocol_max")] int ProtocolMax,
    [property: JsonPropertyName("launcher_contract")] int LauncherContract,
    [property: JsonPropertyName("payloads")] IReadOnlyList<CompanionPayloadEntry> Payloads);

// The prebuilt companion payloads baked into the server image under
// /opt/harness/companion/<version>/ with a manifest (specification section 6.3). Exactly one
// version is carried, and it is the one offered: the parent's version is authoritative. Missing
// payloads are a reported state, never a failure of the server.
internal sealed class CompanionPayloadStore
{
    internal const string RootConfigurationKey = "Companion:PayloadRoot";
    internal const string DefaultRoot = "/opt/harness/companion";
    private readonly Lazy<(CompanionPayloadManifest? Manifest, string? Directory, string? Problem)> _loaded;
    private readonly ILogger<CompanionPayloadStore> _logger;

    public CompanionPayloadStore(IConfiguration configuration, ILogger<CompanionPayloadStore> logger)
    {
        _logger = logger;
        var root = configuration[RootConfigurationKey] ?? DefaultRoot;
        _loaded = new(() => Load(root), LazyThreadSafetyMode.ExecutionAndPublication);
    }

    internal CompanionPayloadManifest? Manifest => _loaded.Value.Manifest;
    internal string? Problem => _loaded.Value.Problem;

    internal CompanionPayloadEntry? Find(string platform, string arch) =>
        Manifest?.Payloads.FirstOrDefault(entry =>
            string.Equals(entry.Platform, platform, StringComparison.Ordinal) && string.Equals(entry.Arch, arch, StringComparison.Ordinal));

    internal string PathOf(CompanionPayloadEntry entry) =>
        Path.Combine(_loaded.Value.Directory ?? throw new InvalidOperationException("No companion payload directory is loaded."), entry.File);

    private (CompanionPayloadManifest?, string?, string?) Load(string root)
    {
        try
        {
            if (!Directory.Exists(root)) return (null, null, "This Harness image carries no companion payloads.");
            var versions = Directory.GetDirectories(root);
            if (versions.Length == 0) return (null, null, "This Harness image carries no companion payloads.");
            if (versions.Length > 1) return (null, null, "This Harness image carries more than one companion version.");
            var directory = versions[0];
            var manifestPath = Path.Combine(directory, "manifest.json");
            if (!File.Exists(manifestPath)) return (null, null, "The companion payload manifest is missing.");
            var info = new FileInfo(manifestPath);
            if (info.Length > 1024 * 1024) return (null, null, "The companion payload manifest is too large.");
            var manifest = JsonSerializer.Deserialize<CompanionPayloadManifest>(File.ReadAllBytes(manifestPath), new JsonSerializerOptions
            {
                RespectNullableAnnotations = true,
                RespectRequiredConstructorParameters = true
            }) ?? throw new InvalidDataException("The companion payload manifest is empty.");
            if (manifest.Schema != 1 || manifest.Version != Path.GetFileName(directory))
                return (null, null, "The companion payload manifest does not match its directory.");
            foreach (var entry in manifest.Payloads)
            {
                if (entry.File != Path.GetFileName(entry.File) || entry.SetupFileName != Path.GetFileName(entry.SetupFileName)
                    || entry.Sha256.Length != 64 || entry.Size <= 0)
                    return (null, null, "The companion payload manifest has an invalid entry.");
                var payload = new FileInfo(Path.Combine(directory, entry.File));
                if (!payload.Exists || payload.Length != entry.Size)
                    return (null, null, $"The companion payload for {entry.Platform}/{entry.Arch} is missing or has the wrong size.");
            }
            return (manifest, directory, null);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            if (_logger.IsEnabled(LogLevel.Warning)) _logger.LogWarning(exception, "Could not load the companion payload manifest");
            return (null, null, "The companion payload manifest could not be read.");
        }
    }
}
