// Pack trees live on the Linux tools volume; their Unix modes are part of the layout contract.
#pragma warning disable CA1416
using System.Text;
using System.Text.Json;

internal sealed record LanguagePackIndexEntry(string Id, string Version, string ManifestSha256);

/// <summary>An installed pack as published in the tools volume: its manifest and directory.</summary>
internal sealed record InstalledLanguagePack(LanguagePackManifest Manifest, string Directory)
{
    internal string Id => Manifest.Id;
    internal string Version => Manifest.Version;
}

/// <summary>
/// Tools-volume layout (docs/language-packs.md): <c>packs/&lt;id&gt;/&lt;version&gt;/manifest.json</c> and
/// <c>components/&lt;component&gt;/</c>; <c>packs/index.json</c> is the commit point listing the published
/// version of each pack; <c>.staging/</c> and <c>.trash/</c> hold in-flight and retired trees on the
/// same filesystem so publication is a rename. The server owns writes (rw at <c>Tools:RootPath</c>);
/// the execution sidecar mounts the same tree read-only at <see cref="SidecarRoot"/>.
/// </summary>
internal sealed class LanguagePackFiles(string root)
{
    internal const string SidecarRoot = "/opt/harness-tools";
    internal const string DefaultServerRoot = "/var/lib/harness/tools";
    internal const string IndexSchema = "harness.language-pack-index/1";
    private const int MaximumIndexBytes = 65_536;

    internal string Root { get; } = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
    internal string PacksDirectory => Path.Combine(Root, "packs");
    internal string IndexPath => Path.Combine(PacksDirectory, "index.json");
    internal string StagingDirectory => Path.Combine(Root, ".staging");
    internal string TrashDirectory => Path.Combine(Root, ".trash");

    internal string PackDirectory(string id, string version) => Path.Combine(PacksDirectory, id, version);

    internal static LanguagePackFiles FromConfiguration(IConfiguration configuration)
    {
        var configured = configuration["Tools:RootPath"];
        var root = string.IsNullOrWhiteSpace(configured) ? DefaultServerRoot : configured;
        if (!Path.IsPathFullyQualified(root))
            throw new InvalidOperationException("Configuration 'Tools:RootPath' must be an absolute path.");
        return new LanguagePackFiles(root);
    }

    /// <summary>Creates the private directories; throws when the tools volume is not writable.</summary>
    internal void EnsureWritable()
    {
        Directory.CreateDirectory(PacksDirectory);
        Directory.CreateDirectory(StagingDirectory);
        Directory.CreateDirectory(TrashDirectory);
        var probe = Path.Combine(StagingDirectory, $".probe-{Guid.NewGuid():N}");
        File.WriteAllBytes(probe, []);
        File.Delete(probe);
    }

    internal IReadOnlyList<LanguagePackIndexEntry> ReadIndex()
    {
        if (!File.Exists(IndexPath)) return [];
        var info = new FileInfo(IndexPath);
        if (info.LinkTarget is not null || info.Length > MaximumIndexBytes)
            throw new InvalidDataException("Language-pack index is not a bounded regular file.");
        using var document = JsonDocument.Parse(File.ReadAllBytes(IndexPath), new JsonDocumentOptions { MaxDepth = 8 });
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object || root.EnumerateObject().Count() != 2
            || !root.TryGetProperty("schema", out var schema) || schema.GetString() != IndexSchema
            || !root.TryGetProperty("packs", out var packs) || packs.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("Language-pack index has an unsupported shape.");
        var entries = new List<LanguagePackIndexEntry>();
        foreach (var item in packs.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object || item.EnumerateObject().Count() != 3
                || !item.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.String
                || !item.TryGetProperty("version", out var version) || version.ValueKind != JsonValueKind.String
                || !item.TryGetProperty("manifest_sha256", out var sha) || sha.ValueKind != JsonValueKind.String)
                throw new InvalidDataException("Language-pack index entry has an unsupported shape.");
            var entry = new LanguagePackIndexEntry(id.GetString()!, version.GetString()!, sha.GetString()!);
            if (!LanguagePackManifest.IsSafeRelativePath(entry.Id) || entry.Id.Contains('/')
                || !LanguagePackManifest.IsSafeRelativePath(entry.Version) || entry.Version.Contains('/')
                || entry.ManifestSha256.Length != 64 || entries.Any(existing => existing.Id == entry.Id))
                throw new InvalidDataException("Language-pack index entry is invalid or duplicated.");
            entries.Add(entry);
        }
        return entries;
    }

    /// <summary>Reads and verifies every published pack; a damaged pack is reported, not loaded.</summary>
    internal (IReadOnlyList<InstalledLanguagePack> Packs, IReadOnlyList<string> Problems) ReadInstalled()
    {
        var packs = new List<InstalledLanguagePack>();
        var problems = new List<string>();
        foreach (var entry in ReadIndex())
        {
            try { packs.Add(ReadInstalled(entry)); }
            catch (Exception exception) when (exception is IOException or InvalidDataException or FormatException
                                              or UnauthorizedAccessException)
            {
                problems.Add($"{entry.Id} {entry.Version}: {exception.Message}");
            }
        }
        return (packs, problems);
    }

    internal InstalledLanguagePack ReadInstalled(LanguagePackIndexEntry entry)
    {
        var directory = PackDirectory(entry.Id, entry.Version);
        var manifestPath = Path.Combine(directory, "manifest.json");
        var info = new FileInfo(manifestPath);
        if (!info.Exists || info.LinkTarget is not null || info.Length > LanguagePackManifest.MaximumManifestBytes)
            throw new InvalidDataException("published manifest is missing or not a bounded regular file");
        var manifest = LanguagePackManifest.Parse(File.ReadAllBytes(manifestPath));
        if (manifest.Id != entry.Id || manifest.Version != entry.Version || manifest.Sha256 != entry.ManifestSha256)
            throw new InvalidDataException("published manifest does not match the index");
        return new InstalledLanguagePack(manifest, directory);
    }

    /// <summary>Atomically replaces the index (temporary file, fsync, rename, directory fsync).</summary>
    internal void WriteIndex(IEnumerable<LanguagePackIndexEntry> entries)
    {
        Directory.CreateDirectory(PacksDirectory);
        var ordered = entries.OrderBy(entry => entry.Id, StringComparer.Ordinal).ToArray();
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new
        {
            schema = IndexSchema,
            packs = ordered.Select(entry => new { id = entry.Id, version = entry.Version, manifest_sha256 = entry.ManifestSha256 })
        }, new JsonSerializerOptions { WriteIndented = true });
        var temporary = Path.Combine(PacksDirectory, $".index-{Guid.NewGuid():N}.tmp");
        try
        {
            using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write))
            {
                file.Write(bytes);
                file.Flush(flushToDisk: true);
            }
            File.Move(temporary, IndexPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
        LinuxDirectoryDurability.Synchronize(PacksDirectory, "Language-pack index directory");
    }

    /// <summary>
    /// Publishes a fully staged pack directory. Order: retire any same-version tree, rename the
    /// stage into place, then commit the index. A failure before the index commit restores the
    /// previous tree, so the published state is always the old pack or the new one. After the
    /// commit, other versions of the pack are retired; running language servers of an old version
    /// are restarted by the sidecar when it observes the new index.
    /// </summary>
    internal void Publish(string stagedPack, LanguagePackManifest manifest)
    {
        var parent = Path.Combine(PacksDirectory, manifest.Id);
        Directory.CreateDirectory(parent);
        var target = PackDirectory(manifest.Id, manifest.Version);
        string? displaced = null;
        if (Directory.Exists(target))
        {
            displaced = Path.Combine(TrashDirectory, $"{manifest.Id}-{manifest.Version}-{Guid.NewGuid():N}");
            Directory.Move(target, displaced);
        }
        var index = ReadIndex();
        try
        {
            Directory.Move(stagedPack, target);
            LinuxDirectoryDurability.Synchronize(parent, "Language-pack directory");
            WriteIndex(index.Where(entry => entry.Id != manifest.Id)
                .Append(new LanguagePackIndexEntry(manifest.Id, manifest.Version, manifest.Sha256)));
        }
        catch
        {
            if (Directory.Exists(target) && !Directory.Exists(stagedPack)) Directory.Move(target, stagedPack);
            if (displaced is not null && Directory.Exists(displaced)) Directory.Move(displaced, target);
            throw;
        }
        if (displaced is not null) DeleteTree(displaced);
        foreach (var previous in index.Where(entry => entry.Id == manifest.Id && entry.Version != manifest.Version))
            Retire(PackDirectory(previous.Id, previous.Version));
    }

    /// <summary>Unpublishes a pack (index first), then deletes its files.</summary>
    internal void Remove(string id)
    {
        var index = ReadIndex();
        if (index.Any(entry => entry.Id == id)) WriteIndex(index.Where(entry => entry.Id != id));
        var directory = Path.Combine(PacksDirectory, id);
        if (Directory.Exists(directory)) Retire(directory);
    }

    /// <summary>Removes abandoned staging and trash trees (startup, single-writer server).</summary>
    internal void RemoveAbandoned()
    {
        foreach (var directory in new[] { StagingDirectory, TrashDirectory })
        {
            if (!Directory.Exists(directory)) continue;
            foreach (var entry in new DirectoryInfo(directory).EnumerateFileSystemInfos())
            {
                if (entry is DirectoryInfo tree && tree.LinkTarget is null) DeleteTree(tree.FullName);
                else entry.Delete();
            }
        }
        // Unpublished version trees beside the published one (an interrupted upgrade).
        var published = ReadIndex().ToDictionary(entry => entry.Id, entry => entry.Version, StringComparer.Ordinal);
        if (!Directory.Exists(PacksDirectory)) return;
        foreach (var pack in new DirectoryInfo(PacksDirectory).EnumerateDirectories())
        {
            if (pack.LinkTarget is not null) continue;
            foreach (var version in pack.EnumerateDirectories())
                if (!published.TryGetValue(pack.Name, out var current) || current != version.Name)
                    Retire(version.FullName);
            if (!pack.EnumerateFileSystemInfos().Any()) pack.Delete();
        }
    }

    internal string CreateStage()
    {
        Directory.CreateDirectory(StagingDirectory);
        var stage = Path.Combine(StagingDirectory, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stage);
        return stage;
    }

    private void Retire(string directory)
    {
        Directory.CreateDirectory(TrashDirectory);
        var trash = Path.Combine(TrashDirectory, Guid.NewGuid().ToString("N"));
        Directory.Move(directory, trash);
        DeleteTree(trash);
    }

    internal static void DeleteTree(string directory)
    {
        // Pack trees contain no links (extraction refuses them); make read-only
        // directories removable before the recursive delete.
        foreach (var child in Directory.EnumerateDirectories(directory, "*", SearchOption.AllDirectories))
            File.SetUnixFileMode(child, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        Directory.Delete(directory, recursive: true);
    }
}

/// <summary>
/// Command environment contributed by installed packs (their <c>toolchain</c>): PATH directories
/// placed after the root's <c>.tools/bin</c> and before the system PATH, and extra variables. Read
/// from the read-only sidecar mount and cached by index file identity; a missing or damaged index
/// contributes nothing (commands keep the base environment).
/// </summary>
internal static class LanguagePackToolchainEnvironment
{
    private static readonly Lock Gate = new();
    private static (DateTime Modified, long Length, string[] Path, KeyValuePair<string, string>[] Variables)? _cache;

    internal static (IReadOnlyList<string> Path, IReadOnlyList<KeyValuePair<string, string>> Variables) ForExecution(
        string toolsRoot = LanguagePackFiles.SidecarRoot)
    {
        var files = new LanguagePackFiles(toolsRoot);
        FileInfo index;
        try
        {
            index = new FileInfo(files.IndexPath);
            if (!index.Exists) return ([], []);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return ([], []); }
        lock (Gate)
        {
            if (_cache is { } cached && cached.Modified == index.LastWriteTimeUtc && cached.Length == index.Length
                && toolsRoot == LanguagePackFiles.SidecarRoot)
                return (cached.Path, cached.Variables);
        }
        var (packs, _) = TryReadInstalled(files);
        var path = new List<string>();
        var variables = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var pack in packs.OrderBy(pack => pack.Id, StringComparer.Ordinal))
        {
            path.AddRange(pack.Manifest.Toolchain.Path.Select(entry => pack.Manifest.Expand(entry, pack.Directory)));
            foreach (var (name, value) in pack.Manifest.Toolchain.Environment)
                variables.TryAdd(name, pack.Manifest.Expand(value, pack.Directory));
        }
        var result = (path.ToArray(), variables.ToArray());
        if (toolsRoot == LanguagePackFiles.SidecarRoot)
            lock (Gate) _cache = (index.LastWriteTimeUtc, index.Length, result.Item1, result.Item2);
        return result;
    }

    private static (IReadOnlyList<InstalledLanguagePack>, IReadOnlyList<string>) TryReadInstalled(LanguagePackFiles files)
    {
        try { return files.ReadInstalled(); }
        catch (Exception exception) when (exception is IOException or InvalidDataException or JsonException
                                          or UnauthorizedAccessException)
        {
            return ([], [exception.Message]);
        }
    }

    internal static string WithToolchainPath(string toolsBin, string systemPath, IReadOnlyList<string> packPath) =>
        packPath.Count == 0 ? $"{toolsBin}:{systemPath}" : $"{toolsBin}:{string.Join(':', packPath)}:{systemPath}";
}

/// <summary>Bounded UTF-8 text helpers shared by the pack runtime.</summary>
internal static class LanguagePackText
{
    internal static readonly UTF8Encoding StrictUtf8 = new(false, true);
}
