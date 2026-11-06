using System.Text;
using System.Text.Json;

internal sealed record WebSearchPreferences(bool Enabled, string SafeSearch, string Country, string Language);
internal sealed record WebSearchSettingsView(Guid Revision, bool Enabled, bool KeyConfigured,
    string SafeSearch, string Country, string Language, string[] Countries, string[] Languages);
internal sealed record WebSearchSettingsUpdate(Guid ExpectedRevision, bool Enabled, string SafeSearch,
    string Country, string Language, string KeyAction = "keep", string? ApiKey = null)
{
    // Exception/log interpolation must not reveal a posted credential.
    public override string ToString() => "WebSearchSettingsUpdate [credential redacted]";
}

internal sealed class WebSearchConfiguration(Guid revision, WebSearchPreferences preferences, string? key)
{
    internal Guid Revision { get; } = revision;
    internal WebSearchPreferences Preferences { get; } = preferences;
    internal string? Key { get; } = key;
    internal WebSearchSettingsView Public() => new(Revision, Preferences.Enabled, Key is not null,
        Preferences.SafeSearch, Preferences.Country, Preferences.Language, WebSearchTool.Countries, WebSearchTool.Languages);
    public override string ToString() => "WebSearchConfiguration [credential redacted]";
}

// Instance configuration (spec 9.1) in single-server atomic file storage: key and
// settings replace together, avoiding a file/DB partial commit. One short store lock,
// not a network lock. No copies are put in canonical history, browser storage or
// workspaces. Searches run for one owner; their results stay private (WebSearchService).
// Earlier versions kept one file per account: at server start (AdoptLegacyState) a single one
// becomes the instance's file, and more than one is an operator decision, reported without
// reading either key.
internal sealed class WebSearchSettingsStore
{
    private const int MaximumFileBytes = 16 * 1024;
    private readonly string root;
    private readonly SemaphoreSlim gate = new(1, 1);
    // Why the earlier per-account settings could not become the instance's at start, until a restart adopts them.
    private string? legacyUnadopted;
    // The configuration this process last read and confirmed durable, or published and confirmed; null after a failure.
    // Guarded by the gate. It lets an operation recheck its revision without reading and confirming the file again.
    private WebSearchConfiguration? confirmed;
    private readonly Action<string, bool> synchronizeDirectory =
        (path, noFollow) => LinuxDirectoryDurability.Synchronize(path, "Web Search settings directory", noFollow);
    private readonly Action<string, string> publishFile =
        (source, target) => File.Move(source, target, overwrite: true);
    private readonly Action<string> removeFile = File.Delete;

    internal WebSearchSettingsStore(string rootPath) { root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootPath)); }
    internal WebSearchSettingsStore(string rootPath, Action<string, bool> synchronizeDirectory,
        Action<string, string> publishFile, Action<string> removeFile) : this(rootPath)
    {
        this.synchronizeDirectory = synchronizeDirectory ?? throw new ArgumentNullException(nameof(synchronizeDirectory));
        this.publishFile = publishFile ?? throw new ArgumentNullException(nameof(publishFile));
        this.removeFile = removeFile ?? throw new ArgumentNullException(nameof(removeFile));
    }
    public WebSearchSettingsStore(IConfiguration configuration) : this(
        configuration["WebSearch:StatePath"] ?? "/var/lib/harness/web-search")
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        foreach (var exposed in OwnerRuntimeSettings.ExposedRoots(configuration))
            if (string.Equals(root.TrimEnd(Path.DirectorySeparatorChar), exposed.TrimEnd(Path.DirectorySeparatorChar), comparison)
                || root.StartsWith(exposed.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, comparison))
                throw new InvalidOperationException("Web Search state must be outside agent workspaces and shared execution-control mounts.");
    }

    internal Task<WebSearchConfiguration> ReadAsync(CancellationToken token) =>
        ReadAndUseAsync(static configuration => configuration, token);

    // The short synchronous consumer and an acknowledged settings replacement
    // are ordered by the same gate. Never hold it across network work or await
    // another store operation from inside the consumer.
    internal Task<T> ReadAndUseAsync<T>(Func<WebSearchConfiguration, T> consume, CancellationToken token) =>
        UseAsync(null, consume, token);

    // The same, for an operation that already read revision `expected` from the file: while that is still the
    // configuration this process confirmed and has not replaced since, it is used without reading the file again.
    // Anything else (another revision, or a failed read or write since) reads and confirms the file as above.
    internal Task<T> ReadAndUseAsync<T>(Guid expected, Func<WebSearchConfiguration, T> consume, CancellationToken token) =>
        UseAsync(expected, consume, token);

    private async Task<T> UseAsync<T>(Guid? expected, Func<WebSearchConfiguration, T> consume, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(consume);
        await gate.WaitAsync(token);
        try
        {
            WebSearchConfiguration configuration;
            if (expected is { } revision && confirmed is { } current && current.Revision == revision) configuration = current;
            else
            {
                confirmed = null;
                try { configuration = await ReadCoreAsync(token); }
                catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or ArgumentException or KeyNotFoundException or FormatException or AggregateException)
                { throw new WebSearchException("configuration_unavailable", "Web Search settings could not be read safely. Check the server-only storage and reload Settings.", persistenceFailure: PrivatePersistenceCause(failure)); }
                confirmed = configuration;
            }
            token.ThrowIfCancellationRequested();
            return consume(configuration);
        }
        finally { gate.Release(); }
    }

    internal async Task<WebSearchSettingsView> UpdateAsync(WebSearchSettingsUpdate update, CancellationToken token, Action? committed = null)
    {
        var country = update.Country?.ToUpperInvariant();
        var language = update.Language?.ToLowerInvariant();
        if (update.SafeSearch is not ("off" or "moderate" or "strict")
            || country is null || !WebSearchTool.Countries.Contains(country, StringComparer.Ordinal)
            || language is null || !WebSearchTool.Languages.Contains(language, StringComparer.Ordinal)
            || update.KeyAction is not ("keep" or "replace" or "remove")
            || update.KeyAction == "replace" && !ValidKey(update.ApiKey)
            || update.KeyAction != "replace" && update.ApiKey is not null)
            throw new WebSearchException("invalid_settings", "Choose supported search defaults and a key action. Replacement keys must be nonblank printable ASCII (up to 4,096 characters) without whitespace. Use Remove key to clear a saved key.");
        await gate.WaitAsync(token);
        try
        {
            confirmed = null;
            var previous = await ReadCoreAsync(token);
            if (update.ExpectedRevision != previous.Revision)
                throw new WebSearchException("settings_conflict", "Web Search settings changed. Reload before saving; the existing key was not changed.");
            var key = update.KeyAction switch { "replace" => update.ApiKey, "remove" => null, _ => previous.Key };
            if (update.Enabled && key is null)
                throw new WebSearchException("invalid_settings", "Configure a Brave API key before enabling searches, or disable Web Search while removing the key.");
            var configuration = new WebSearchConfiguration(Guid.NewGuid(), new(update.Enabled, update.SafeSearch, country, language), key);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(new
            { version = 1, revision = configuration.Revision, enabled = update.Enabled, safeSearch = update.SafeSearch, country, language, apiKey = key });
            if (bytes.Length > MaximumFileBytes) throw new WebSearchException("invalid_settings", "Web Search settings exceed their storage limit.");
            EnsureRoot();
            var path = FilePath(); CheckRegular(path);
            var temporary = Path.Combine(root, $".instance.{Guid.NewGuid():N}.tmp");
            var created = false;
            var published = false;
            Exception? primary = null;
            try
            {
                var options = new FileStreamOptions
                {
                    Mode = FileMode.CreateNew,
                    Access = FileAccess.Write,
                    Share = FileShare.None,
                    Options = FileOptions.Asynchronous | FileOptions.WriteThrough
                };
                if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                var stream = new FileStream(temporary, options);
                created = true;
                Exception? writeFailure = null;
                try
                {
                    if (!OperatingSystem.IsWindows())
                        File.SetUnixFileMode(stream.SafeFileHandle, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                    await stream.WriteAsync(bytes, token);
                    stream.Flush(flushToDisk: true);
                }
                catch (Exception failure) { writeFailure = failure; throw; }
                finally
                {
                    try { await stream.DisposeAsync(); }
                    catch (Exception cleanup) when (writeFailure is not null)
                    { throw new AggregateException("Web Search settings write and file close failed.", writeFailure, cleanup); }
                }
                token.ThrowIfCancellationRequested();
                // Atomic visibility commits the revision and invalidates old
                // caches before any later fallible directory confirmation.
                publishFile(temporary, path);
                published = true;
                // Cache/status invalidation is in the same ordered commit as
                // replacement. A later save/result cannot be erased by a delayed
                // continuation of this older update. This callback does no I/O.
                committed?.Invoke();
                ConfirmRootAndAncestors();
                confirmed = configuration;
            }
            catch (Exception failure) { primary = failure; throw; }
            finally
            {
                if (created && !published)
                    try
                    {
                        removeFile(temporary);
                        ConfirmRootAndAncestors();
                    }
                    catch (Exception cleanup) when (primary is not null)
                    { throw new AggregateException("Web Search settings publication and temporary-file cleanup failed.", primary, cleanup); }
            }
            return configuration.Public();
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or KeyNotFoundException or FormatException or AggregateException)
        { throw new WebSearchException("configuration_unavailable", "Web Search settings could not be stored or verified. Reload to determine the saved state before retrying; no credential is returned.", persistenceFailure: PrivatePersistenceCause(failure)); }
        finally { gate.Release(); }
    }

    private async Task<WebSearchConfiguration> ReadCoreAsync(CancellationToken token)
    {
        CheckRoot();
        var path = FilePath();
        CheckRegular(path);
        FileStream stream;
        try { stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 4096, FileOptions.Asynchronous); }
        catch (Exception missing) when (missing is FileNotFoundException or DirectoryNotFoundException)
        {
            // Unconfigured, unless settings an earlier version saved are waiting for an operator: those are not to be shadowed.
            return legacyUnadopted is null ? Defaults() : throw new WebSearchException("configuration_unavailable", legacyUnadopted);
        }
        await using (stream)
        {
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            await using var bounded = new BoundedReadStream(stream, MaximumFileBytes,
                () => new WebSearchException("configuration_unavailable", "Stored Web Search settings exceed their size limit."), leaveOpen: true);
            using var document = await JsonDocument.ParseAsync(bounded, new JsonDocumentOptions { MaxDepth = 3 }, token);
            var value = document.RootElement;
            var fields = new HashSet<string>(StringComparer.Ordinal);
            if (value.ValueKind != JsonValueKind.Object) throw new JsonException();
            foreach (var field in value.EnumerateObject()) if (!fields.Add(field.Name)) throw new JsonException();
            if (fields.Count != 7 || value.GetProperty("version").GetInt32() != 1) throw new JsonException();
            var revision = value.GetProperty("revision").GetGuid();
            var enabled = value.GetProperty("enabled").GetBoolean();
            var safe = value.GetProperty("safeSearch").GetString()!;
            var country = value.GetProperty("country").GetString()!;
            var language = value.GetProperty("language").GetString()!;
            var key = value.GetProperty("apiKey").ValueKind == JsonValueKind.Null ? null : value.GetProperty("apiKey").GetString();
            if (revision == Guid.Empty || safe is not ("off" or "moderate" or "strict")
                || !WebSearchTool.Countries.Contains(country, StringComparer.Ordinal) || !WebSearchTool.Languages.Contains(language, StringComparer.Ordinal)
                || key is not null && !ValidKey(key) || enabled && key is null) throw new JsonException();
            if (OperatingSystem.IsLinux())
            {
                RandomAccess.FlushToDisk(stream.SafeFileHandle);
                ConfirmRootAndAncestors();
            }
            return new(revision, new(enabled, safe, country, language), key);
        }
    }

    private static WebSearchConfiguration Defaults() => new(Guid.Empty, new(false, "moderate", "US", "en"), null);
    internal static bool ValidKey(string? key) => key is { Length: > 0 and <= 4096 } && key.All(c => c is >= '!' and <= '~');
    private string FilePath() => Path.Combine(root, "instance.json");

    /// <summary>
    /// The migration step for settings an earlier version saved per account, run once as the server starts (Program.cs), never on
    /// a read. Before anything is served, so nothing it moves can race a save. A failure does not stop the server: Web Search
    /// reports it in place of being unconfigured until a restart after the operator's fix adopts them.
    /// </summary>
    /// <returns>Why a legacy file could not be adopted, for the caller to log (reads then answer unavailable); null when one was
    /// adopted or there was none.</returns>
    internal Exception? AdoptLegacyState()
    {
        gate.Wait();
        try
        {
            CheckRoot();
            var path = FilePath();
            CheckRegular(path);
            if (File.Exists(path) || !Directory.Exists(root)) return null;
            var legacy = Directory.EnumerateFiles(root, "*.json")
                .Where(file => Guid.TryParseExact(Path.GetFileNameWithoutExtension(file), "N", out _))
                .ToArray();
            if (legacy.Length == 0) return null;
            if (legacy.Length > 1)
            {
                legacyUnadopted = "Web Search has settings saved by more than one account. An operator must keep one of them in the Web Search state directory, then restart the server.";
                return new WebSearchException("configuration_unavailable", $"{legacy.Length} legacy per-account settings files: {string.Join(", ", legacy.Select(Path.GetFileName))}.");
            }
            CheckRegular(legacy[0]);
            publishFile(legacy[0], path);
            ConfirmRootAndAncestors();
            return null;
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or WebSearchException)
        {
            legacyUnadopted = "Web Search settings saved by an earlier version could not be adopted. Check the server-only storage, then restart the server.";
            return failure;
        }
        finally { gate.Release(); }
    }
    private void CheckRoot()
    {
        // Ancestors are administrator-controlled mounts; never accept an actual
        // configured state directory or credential file replaced by a symlink.
        var info = new DirectoryInfo(root);
        if (info.LinkTarget is not null || info.Exists && (info.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new WebSearchException("configuration_unavailable", "Web Search state must use a real server-only directory, not a symbolic link.");
    }
    private void EnsureRoot()
    {
        CheckRoot();
        if (!OperatingSystem.IsWindows()) Directory.CreateDirectory(root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        else Directory.CreateDirectory(root);
        CheckRoot();
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        ConfirmRootAndAncestors();
    }

    private void ConfirmRootAndAncestors()
    {
        if (!OperatingSystem.IsLinux()) return;
        // The root is private and rejects links; ancestors are trusted operator
        // configuration. Stateless confirmation covers earlier partial bootstrap.
        synchronizeDirectory(root, true);
        for (var parent = Path.GetDirectoryName(root); parent is not null; parent = Path.GetDirectoryName(parent))
            synchronizeDirectory(parent, false);
    }

    // Parser/transport failures retain their existing secret-erasing policy.
    // Only this store's I/O and compound cleanup failures keep private causes.
    private static Exception? PrivatePersistenceCause(Exception failure) =>
        failure is IOException or UnauthorizedAccessException or AggregateException ? failure : null;
    private static void CheckRegular(string path)
    {
        var info = new FileInfo(path);
        if (info.LinkTarget is not null || info.Exists && (info.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
            throw new WebSearchException("configuration_unavailable", "Web Search state must be a regular protected file.");
    }
}
