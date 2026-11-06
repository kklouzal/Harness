// Pack trees live on the Linux tools volume; their Unix modes are part of the layout contract.
#pragma warning disable CA1416
using System.Text;
using System.Text.Json;

/// <summary>
/// One published pack: <c>Directory</c> is its leaf directory under <c>packs/&lt;id&gt;/</c>, unique per
/// install (<c>&lt;version&gt;-&lt;random&gt;</c>), so publishing never displaces a tree before the index commit.
/// </summary>
internal sealed record LanguagePackIndexEntry(string Id, string Version, string ManifestSha256, string Directory);

/// <summary>An installed pack as published in the tools volume: its manifest and directory.</summary>
internal sealed record InstalledLanguagePack(LanguagePackManifest Manifest, string Directory)
{
    internal string Id => Manifest.Id;
    internal string Version => Manifest.Version;
}

/// <summary>
/// Tools-volume layout (docs/language-packs.md): <c>packs/&lt;id&gt;/&lt;version&gt;-&lt;random&gt;/manifest.json</c>
/// and <c>components/&lt;component&gt;/</c>; <c>packs/index.json</c> is the commit point naming the published
/// directory of each pack; <c>.staging/</c> and <c>.trash/</c> hold in-flight and retired trees on the
/// same filesystem so publication is a rename. Retired trees stay in <c>.trash/</c> for
/// <see cref="RetirementGrace"/> (running language servers and commands may still use them) and
/// are deleted by a later operation or at startup. The server owns writes (rw at
/// <c>Tools:RootPath</c>); the owner's execution container mounts the same tree read-only at <see cref="ExecutionMountRoot"/>.
/// </summary>
internal sealed class LanguagePackFiles(string root, TimeProvider? timeProvider = null)
{
    internal const string ExecutionMountRoot = "/opt/harness-tools";
    internal const string DefaultServerRoot = "/var/lib/harness/tools";
    internal const string IndexSchema = "harness.language-pack-index/2";
    internal static readonly TimeSpan RetirementGrace = TimeSpan.FromMinutes(15);
    internal const int MaximumIndexBytes = 65_536;
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;

    internal string Root { get; } = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
    internal string PacksDirectory => Path.Combine(Root, "packs");
    internal string IndexPath => Path.Combine(PacksDirectory, "index.json");
    internal string StagingDirectory => Path.Combine(Root, ".staging");
    internal string TrashDirectory => Path.Combine(Root, ".trash");

    internal string PackDirectory(LanguagePackIndexEntry entry) => Path.Combine(PacksDirectory, entry.Id, entry.Directory);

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
        return ParseIndex(File.ReadAllBytes(IndexPath));
    }

    internal static IReadOnlyList<LanguagePackIndexEntry> ParseIndex(byte[] bytes)
    {
        using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 8 });
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object || root.EnumerateObject().Count() != 2
            || !root.TryGetProperty("schema", out var schema) || schema.ValueKind != JsonValueKind.String
            || schema.GetString() != IndexSchema
            || !root.TryGetProperty("packs", out var packs) || packs.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("Language-pack index has an unsupported shape.");
        var entries = new List<LanguagePackIndexEntry>();
        foreach (var item in packs.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object || item.EnumerateObject().Count() != 4
                || !TryText(item, "id", out var id) || !TryText(item, "version", out var version)
                || !TryText(item, "manifest_sha256", out var sha) || !TryText(item, "directory", out var directory))
                throw new InvalidDataException("Language-pack index entry has an unsupported shape.");
            var entry = new LanguagePackIndexEntry(id, version, sha, directory);
            if (!IsSegment(entry.Id) || !IsSegment(entry.Version) || !IsSegment(entry.Directory)
                || !entry.Directory.StartsWith(entry.Version + "-", StringComparison.Ordinal)
                || entry.ManifestSha256.Length != 64 || entries.Any(existing => existing.Id == entry.Id))
                throw new InvalidDataException("Language-pack index entry is invalid or duplicated.");
            entries.Add(entry);
        }
        return entries;
    }

    private static bool TryText(JsonElement item, string name, out string value)
    {
        value = item.TryGetProperty(name, out var element) && element.ValueKind == JsonValueKind.String ? element.GetString()! : "";
        return value.Length > 0;
    }

    private static bool IsSegment(string value) => LanguagePackManifest.IsSafeRelativePath(value) && !value.Contains('/');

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
        var directory = PackDirectory(entry);
        var manifestPath = Path.Combine(directory, "manifest.json");
        var info = new FileInfo(manifestPath);
        if (!info.Exists || info.LinkTarget is not null || info.Length > LanguagePackManifest.MaximumManifestBytes)
            throw new InvalidDataException("published manifest is missing or not a bounded regular file");
        var manifest = LanguagePackManifest.Parse(File.ReadAllBytes(manifestPath));
        if (manifest.Id != entry.Id || manifest.Version != entry.Version || manifest.Sha256 != entry.ManifestSha256)
            throw new InvalidDataException("published manifest does not match the index");
        return new InstalledLanguagePack(manifest, directory);
    }

    /// <summary>
    /// Atomically replaces the index (temporary file, fsync, rename): the commit point. The
    /// directory fsync that makes the rename durable follows separately (<see cref="SynchronizePacks"/>).
    /// </summary>
    internal void ReplaceIndex(IEnumerable<LanguagePackIndexEntry> entries)
    {
        Directory.CreateDirectory(PacksDirectory);
        var ordered = entries.OrderBy(entry => entry.Id, StringComparer.Ordinal).ToArray();
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new
        {
            schema = IndexSchema,
            packs = ordered.Select(entry => new
            {
                id = entry.Id,
                version = entry.Version,
                manifest_sha256 = entry.ManifestSha256,
                directory = entry.Directory
            })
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
    }

    internal void SynchronizePacks() => LinuxDirectoryDurability.Synchronize(PacksDirectory, "Language-pack index directory");

    /// <summary>
    /// Publishes a fully staged pack under a new unique directory: flush the staged files to disk,
    /// rename the stage into place, then commit the index. A failure before the index rename removes
    /// the new directory again, so the published state is the old pack or the new one; nothing
    /// published is moved before the commit. Afterwards other directories of the pack are retired.
    /// </summary>
    internal void Publish(string stagedPack, LanguagePackManifest manifest)
    {
        var parent = Path.Combine(PacksDirectory, manifest.Id);
        Directory.CreateDirectory(parent);
        var entry = new LanguagePackIndexEntry(manifest.Id, manifest.Version, manifest.Sha256,
            $"{manifest.Version}-{Guid.NewGuid().ToString("N")[..12]}");
        var target = PackDirectory(entry);
        LinuxDirectoryDurability.SynchronizeFileSystem(stagedPack, "Staged language pack");
        var index = ReadIndex();
        try
        {
            Directory.Move(stagedPack, target);
            LinuxDirectoryDurability.Synchronize(parent, "Language-pack directory");
            ReplaceIndex(index.Where(existing => existing.Id != manifest.Id).Append(entry));
        }
        catch
        {
            if (Directory.Exists(target) && !Directory.Exists(stagedPack)) Directory.Move(target, stagedPack);
            throw;
        }
        // Committed: a failure from here on is reported, but the new pack stays published.
        SynchronizePacks();
        RetireUnpublished(manifest.Id, entry.Directory);
    }

    /// <summary>Unpublishes a pack (index first), then retires its files.</summary>
    internal void Remove(string id)
    {
        var index = ReadIndex();
        if (index.Any(entry => entry.Id == id))
        {
            ReplaceIndex(index.Where(entry => entry.Id != id));
            SynchronizePacks();
        }
        var directory = Path.Combine(PacksDirectory, id);
        if (Directory.Exists(directory)) Retire(directory);
    }

    /// <summary>
    /// Startup recovery (single-writer server): removes abandoned stages, every retired tree and
    /// pack directories the index does not publish (an interrupted upgrade or install).
    /// </summary>
    internal void RemoveAbandoned()
    {
        DeleteChildren(StagingDirectory, _ => true);
        DeleteChildren(TrashDirectory, _ => true);
        if (!Directory.Exists(PacksDirectory)) return;
        var published = ReadIndex().ToDictionary(entry => entry.Id, StringComparer.Ordinal);
        foreach (var pack in new DirectoryInfo(PacksDirectory).EnumerateDirectories())
        {
            if (pack.LinkTarget is not null) continue;
            RetireUnpublished(pack.Name, published.TryGetValue(pack.Name, out var entry) ? entry.Directory : null);
            if (!pack.EnumerateFileSystemInfos().Any()) pack.Delete();
        }
        DeleteChildren(TrashDirectory, _ => true);
    }

    /// <summary>Deletes retired trees older than <see cref="RetirementGrace"/>.</summary>
    internal void DeleteExpiredRetirements()
    {
        var cutoff = _time.GetUtcNow() - RetirementGrace;
        DeleteChildren(TrashDirectory, name =>
        {
            var separator = name.IndexOf('-');
            return separator > 0 && long.TryParse(name[..separator], out var seconds)
                   && DateTimeOffset.FromUnixTimeSeconds(seconds) <= cutoff;
        });
    }

    internal string CreateStage()
    {
        Directory.CreateDirectory(StagingDirectory);
        var stage = Path.Combine(StagingDirectory, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stage);
        return stage;
    }

    private void RetireUnpublished(string id, string? keep)
    {
        var pack = new DirectoryInfo(Path.Combine(PacksDirectory, id));
        if (!pack.Exists) return;
        foreach (var version in pack.EnumerateDirectories())
            if (version.LinkTarget is null && version.Name != keep) Retire(version.FullName);
    }

    // Moved, not deleted: running language servers and commands may still read the tree.
    private void Retire(string directory)
    {
        Directory.CreateDirectory(TrashDirectory);
        Directory.Move(directory, Path.Combine(TrashDirectory, $"{_time.GetUtcNow().ToUnixTimeSeconds()}-{Guid.NewGuid():N}"));
    }

    private static void DeleteChildren(string directory, Func<string, bool> select)
    {
        if (!Directory.Exists(directory)) return;
        foreach (var entry in new DirectoryInfo(directory).EnumerateFileSystemInfos())
        {
            if (!select(entry.Name)) continue;
            if (entry is DirectoryInfo tree && tree.LinkTarget is null) DeleteTree(tree.FullName);
            else entry.Delete();
        }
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
/// from the read-only execution-container mount and cached by index file identity; a missing or damaged index
/// contributes nothing (commands keep the base environment).
/// </summary>
internal static class LanguagePackToolchainEnvironment
{
    private static readonly Lock Gate = new();
    private static (string IndexSha256, string[] Path, KeyValuePair<string, string>[] Variables)? _cache;

    internal static (IReadOnlyList<string> Path, IReadOnlyList<KeyValuePair<string, string>> Variables) ForExecution(
        string toolsRoot = LanguagePackFiles.ExecutionMountRoot)
    {
        var files = new LanguagePackFiles(toolsRoot);
        string indexSha;
        try
        {
            var info = new FileInfo(files.IndexPath);
            if (!info.Exists || info.LinkTarget is not null || info.Length > LanguagePackFiles.MaximumIndexBytes) return ([], []);
            // Keyed by content: a rewritten index of equal length and timestamp is still a change.
            indexSha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(files.IndexPath)));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return ([], []); }
        var cacheable = toolsRoot == LanguagePackFiles.ExecutionMountRoot;
        lock (Gate)
        {
            if (cacheable && _cache is { } cached && cached.IndexSha256 == indexSha)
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
        if (cacheable)
            lock (Gate) _cache = (indexSha, result.Item1, result.Item2);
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

internal sealed record ConfinedText(string? Text, bool Exists, string? Problem);

/// <summary>Bounded UTF-8 text helpers shared by the pack runtime (server and execution container).</summary>
internal static class LanguagePackText
{
    internal static readonly UTF8Encoding StrictUtf8 = new(false, true);

    /// <summary>
    /// Confined (openat2 beneath the root, no symbolic links), bounded, strict UTF-8 read of a
    /// root-relative file. A missing file is <c>(null, false, null)</c>; other failures name the problem.
    /// </summary>
    internal static ConfinedText ReadConfined(string root, string path, int maximumBytes,
        string limitName = "language-server document")
    {
        try
        {
            using var stream = WorkspaceFileSystem.OpenFileForRead(path, root);
            if (stream.Length > maximumBytes)
                return new(null, true, $"the file is larger than the {maximumBytes / 1024} KiB {limitName} limit");
            var bytes = new byte[stream.Length];
            stream.ReadExactly(bytes);
            return new(StrictUtf8.GetString(bytes), true, null);
        }
        catch (IOException exception) when (WorkspaceFileSystem.IsMissingPath(exception)) { return new(null, false, null); }
        catch (DecoderFallbackException) { return new(null, true, "the file is not valid UTF-8 text"); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return new(null, true, "the file could not be read: " + TextBounds.BoundDiagnostic(exception.Message, 200));
        }
    }
}
