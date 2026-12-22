using System.Text.Json;
using Harness.Storage;

/// <summary>
/// Write-only SMB credential change for a project's settings API: <c>keep</c> (default) leaves the
/// stored credential, <c>replace</c> stores the given username/password/domain, <c>remove</c> deletes it.
/// </summary>
internal sealed record SmbCredentialUpdate(string Action = "keep", string? Username = null, string? Password = null, string? Domain = null)
{
    public override string ToString() => $"SmbCredentialUpdate {{ Action = {Action}, Username = {Username}, Domain = {Domain}, Password = [redacted] }}";
}

/// <summary>What the API may show about a stored credential; the password never leaves the server.</summary>
internal sealed record SmbCredentialView(bool Configured, string? Username, string? Domain);

/// <summary>
/// SMB credentials of remote projects, following the Web Search key pattern: a server-only
/// directory (its own volume, never mounted into execution), one 0600 file per project replaced
/// atomically, never returned by the API, logged or copied into the database, workspaces or
/// history. The password is handed to the helper only for a mount request.
/// </summary>
internal sealed class ProjectStorageCredentialStore
{
    internal const string DefaultPath = "/var/lib/harness/storage-credentials";
    private const int MaximumFileBytes = 8 * 1024;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { AllowDuplicateProperties = false };
    private readonly string _root;
    private readonly SemaphoreSlim _gate = new(1, 1);

    internal ProjectStorageCredentialStore(string rootPath)
    {
        if (!Path.IsPathFullyQualified(rootPath)) throw new InvalidOperationException("ProjectStorage:CredentialPath must be absolute.");
        _root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootPath));
    }

    public ProjectStorageCredentialStore(IConfiguration configuration)
        : this(configuration["ProjectStorage:CredentialPath"] ?? DefaultPath)
    {
        string[] exposed =
        [
            .. OwnerRuntimeSettings.ExposedRoots(configuration),
            Path.GetDirectoryName(configuration["ProjectStorage:HelperTokenPath"] ?? StorageHelperProtocol.DefaultTokenPath)!
        ];
        foreach (var path in exposed.Select(path => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path))))
            if (_root == path || _root.StartsWith(path + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                || path.StartsWith(_root + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                throw new InvalidOperationException(
                    "ProjectStorage:CredentialPath must be a server-only directory outside workspaces and shared control mounts.");
    }

    internal async Task<SmbCredentialView> GetViewAsync(Guid projectId, CancellationToken cancellationToken)
    {
        var credential = await ReadAsync(projectId, cancellationToken);
        return new(credential is not null, credential?.Username, credential?.Domain);
    }

    /// <summary>The stored credential, for a mount request only. Null when none is stored.</summary>
    internal async Task<SmbCredential?> ReadAsync(Guid projectId, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try { return await ReadCoreAsync(projectId, cancellationToken); }
        finally { _gate.Release(); }
    }

    /// <summary>
    /// Checks an update without side effects: the validated credential of a <c>replace</c>, null
    /// for <c>keep</c> and <c>remove</c>, or a <see cref="RemoteStorageValidationException"/>.
    /// </summary>
    internal static SmbCredential? Validate(SmbCredentialUpdate update)
    {
        ArgumentNullException.ThrowIfNull(update);
        if (update.Action is not ("keep" or "replace" or "remove")
            || update.Action != "replace" && (update.Username ?? update.Password ?? update.Domain) is not null)
            throw new RemoteStorageValidationException("credential.action",
                "Credential action must be keep, replace (with username and password) or remove, and only replace carries values.");
        return update.Action == "replace"
            ? RemoteStorageValidation.ValidateCredential(new(update.Username!, update.Password!, update.Domain))
            : null;
    }

    internal async Task<SmbCredentialView> UpdateAsync(Guid projectId, SmbCredentialUpdate update, CancellationToken cancellationToken)
    {
        var credential = Validate(update);
        if (update.Action == "keep") return await GetViewAsync(projectId, cancellationToken);
        if (update.Action == "remove")
        {
            await RemoveAsync(projectId, cancellationToken);
            return new(false, null, null);
        }
        if (!OperatingSystem.IsLinux())
            throw new PlatformNotSupportedException("Project storage credentials require the supported Linux server.");
        await _gate.WaitAsync(cancellationToken);
        try
        {
            EnsureRoot();
            RemoveUnpublished(projectId);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(new StoredCredential(1, credential!.Username, credential.Password, credential.Domain), Json);
            var temporary = Path.Combine(_root, $".{projectId:N}.{Guid.NewGuid():N}.tmp");
            var published = false;
            Exception? primary = null;
            try
            {
                await using (var stream = new FileStream(temporary, new FileStreamOptions
                {
                    Mode = FileMode.CreateNew,
                    Access = FileAccess.Write,
                    Share = FileShare.None,
                    Options = FileOptions.WriteThrough,
                    UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
                }))
                {
                    await stream.WriteAsync(bytes, cancellationToken);
                    stream.Flush(flushToDisk: true);
                }
                File.Move(temporary, FilePath(projectId), overwrite: true);
                published = true;
                LinuxDirectoryDurability.Synchronize(_root, "Project storage credential directory");
            }
            catch (Exception failure)
            {
                primary = failure;
                throw;
            }
            finally
            {
                if (!published && File.Exists(temporary))
                    try { File.Delete(temporary); }
                    catch (Exception cleanup) when (primary is not null)
                    { throw new AggregateException("Storing the credential and removing its temporary file both failed.", primary, cleanup); }
            }
            return new(true, credential.Username, credential.Domain);
        }
        finally { _gate.Release(); }
    }

    /// <summary>Deletes a project's credential (project deletion or switching away from SMB).</summary>
    internal async Task RemoveAsync(Guid projectId, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (!Directory.Exists(_root)) return;
            var path = FilePath(projectId);
            if (!RemoveUnpublished(projectId) && !File.Exists(path)) return;
            File.Delete(path);
            LinuxDirectoryDurability.Synchronize(_root, "Project storage credential directory");
        }
        finally { _gate.Release(); }
    }

    // A process that ended between writing a credential and publishing it leaves the password in its temporary file.
    // Writers hold the gate, so any such file is left over.
    private bool RemoveUnpublished(Guid projectId)
    {
        var found = false;
        foreach (var path in Directory.EnumerateFiles(_root, $".{projectId:N}.*.tmp"))
        {
            File.Delete(path);
            found = true;
        }
        return found;
    }

    /// <summary>The projects that have a stored credential file (temporary files are not listed).</summary>
    internal IReadOnlyList<Guid> ListProjectIds()
    {
        if (!Directory.Exists(_root)) return [];
        var ids = new List<Guid>();
        foreach (var path in Directory.EnumerateFiles(_root, "*.json"))
            if (Guid.TryParseExact(Path.GetFileNameWithoutExtension(path), "N", out var id) && id != Guid.Empty) ids.Add(id);
        return ids;
    }

    private sealed record StoredCredential(int Version, string Username, string Password, string? Domain);

    private async Task<SmbCredential?> ReadCoreAsync(Guid projectId, CancellationToken cancellationToken)
    {
        var path = FilePath(projectId);
        var info = new FileInfo(path);
        if (!info.Exists && info.LinkTarget is null) return null;
        if (info.LinkTarget is not null || info.Length > MaximumFileBytes)
            throw new InvalidOperationException("A stored project storage credential is not a regular bounded file.");
        StoredCredential? stored;
        try { stored = JsonSerializer.Deserialize<StoredCredential>(await File.ReadAllBytesAsync(path, cancellationToken), Json); }
        catch (JsonException failure)
        {
            throw new InvalidOperationException("A stored project storage credential is unreadable.", failure);
        }
        if (stored is not { Version: 1 })
            throw new InvalidOperationException("A stored project storage credential has an unsupported format.");
        return RemoteStorageValidation.ValidateCredential(new(stored.Username, stored.Password, stored.Domain));
    }

    [System.Runtime.Versioning.SupportedOSPlatform("linux")]
    private void EnsureRoot()
    {
        if (new DirectoryInfo(_root).LinkTarget is not null)
            throw new InvalidOperationException("The project storage credential directory must not be a symbolic link.");
        Directory.CreateDirectory(_root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        File.SetUnixFileMode(_root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    private string FilePath(Guid projectId) =>
        projectId == Guid.Empty
            ? throw new ArgumentException("A project ID is required.", nameof(projectId))
            : Path.Combine(_root, projectId.ToString("N") + ".json");
}
