using System.Security.Cryptography;

/// <summary>
/// Prepares the exact per-owner directories and a generation's control leaves. Refuses to create anything
/// when the backing filesystem's marker is missing: an empty tree on the wrong disk would look like an
/// owner with no files. Component tokens are per generation and each leaf holds only its own.
/// </summary>
internal sealed class OwnerRuntimeFiles(OwnerRuntimeSettings settings)
{
    private const UnixFileMode OwnerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    private const string ExecutionTemporaryDirectory = "tmp";

    internal void RequireBacking()
    {
        foreach (var root in new[] { settings.ServerWorkspaceRoot, settings.ServerNativeRoot })
            if (!File.Exists(Path.Combine(root, OwnerRuntimeSettings.BackingMarkerName)))
                throw new OwnerRuntimeUnavailableException(OwnerRuntimeUnavailableException.StartFailed,
                    "The execution environment's storage is not available.");
    }

    internal void PrepareOwner(Guid owner)
    {
        RequireBacking();
        var users = Path.Combine(settings.ServerWorkspaceRoot, WorkspaceSettings.UsersDirectory);
        if (!Directory.Exists(users))
            throw new OwnerRuntimeUnavailableException(OwnerRuntimeUnavailableException.StartFailed,
                "The execution environment's storage is not provisioned.");
        Directory.CreateDirectory(settings.ServerOwnerRoot(owner));
        Directory.CreateDirectory(settings.ServerNativeHome(owner), OwnerOnly);
    }

    internal void PrepareGeneration(Guid owner, Guid generation)
    {
        foreach (var component in new[] { OwnerRuntimeSettings.ComponentExecution, OwnerRuntimeSettings.ComponentNative })
        {
            Directory.CreateDirectory(settings.ServerControlLeaf(owner, generation, component), OwnerOnly);
            if (component == OwnerRuntimeSettings.ComponentExecution)
                Directory.CreateDirectory(Path.Combine(settings.ServerControlLeaf(owner, generation, component), ExecutionTemporaryDirectory), OwnerOnly);
            var tokenPath = settings.ControlTokenPath(owner, generation, component);
            using var stream = new FileStream(tokenPath, new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
            });
            stream.Write(System.Text.Encoding.ASCII.GetBytes(Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))));
            stream.Flush(flushToDisk: true);
        }
    }

    /// <summary>
    /// Removes an owner's whole native home: both kinds' accounts, sessions and journals. Refuses a missing backing store, so an
    /// unmounted disk cannot read as done, and a home replaced by a link. The caller proves nothing is running.
    /// </summary>
    internal void EraseNativeHome(Guid owner)
    {
        RequireBacking();
        var home = new DirectoryInfo(settings.ServerNativeHome(owner));
        if (!home.Exists && home.LinkTarget is null) return;
        if (home.LinkTarget is not null)
            throw new OwnerRuntimeUnavailableException(OwnerRuntimeUnavailableException.StorageUnavailable, "This account's native home is not a plain directory.");
        home.Delete(recursive: true);
    }

    /// <summary>Removes a settled generation's control files. Unresolved evidence lives in journals, not here.</summary>
    internal void RetireGeneration(Guid owner, Guid generation)
    {
        var path = Path.Combine(settings.ServerControlRoot, owner.ToString("D"), generation.ToString("D"));
        if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
    }
}
