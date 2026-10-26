using Harness.Storage;

namespace Harness.StorageHelper;

/// <summary>What one probe observed on a filesystem; <see cref="GitCompatibilityProbe.Decide"/> turns it into the report.</summary>
internal sealed record GitCompatibilityObservations(
    string? SetupFailure,
    bool ExclusiveCreate,
    bool AtomicRename,
    bool Symlinks,
    bool FileMode,
    bool CaseSensitive,
    bool HardLinks,
    string? CleanupFailure);

/// <summary>
/// Probes a mounted share for the behaviour git depends on. It runs as the workspace user
/// (uid/gid 1654) in a child process the helper starts through <c>setpriv</c>, so a stalled share
/// blocks only that killable child, and results reflect what git in the sidecar will see.
/// The probe works in a fresh hidden directory at the share root and removes it afterwards.
/// </summary>
internal static class GitCompatibilityProbe
{
    internal const string DirectoryPrefix = ".harness-storage-probe-";

    internal static GitCompatibilityReport Run(string shareRoot) => Decide(Observe(shareRoot));

    internal static GitCompatibilityObservations Observe(string shareRoot)
    {
        var directory = Path.Combine(shareRoot, DirectoryPrefix + Guid.NewGuid().ToString("N"));
        try { Directory.CreateDirectory(directory); }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
        {
            return new($"The workspace user (uid {RemoteStorageValidation.WorkspaceUid}) cannot create a directory on the share: {failure.Message}",
                false, false, false, false, false, false, null);
        }

        bool exclusive = false, rename = false, symlinks = false, mode = false, caseSensitive = false, hardLinks = false;
        string? setupFailure = null;
        try
        {
            // git creates every lock (index.lock, refs/*.lock) with O_CREAT|O_EXCL and commits it
            // by renaming it over the target; both must hold for concurrent git to be safe.
            var target = Path.Combine(directory, "index");
            var lockFile = target + ".lock";
            File.WriteAllText(target, "old");
            using (var created = new FileStream(lockFile, FileMode.CreateNew, FileAccess.Write)) created.Write("new"u8);
            try
            {
                using var second = new FileStream(lockFile, FileMode.CreateNew, FileAccess.Write);
            }
            catch (IOException) when (File.Exists(lockFile)) { exclusive = true; }
            File.Move(lockFile, target, overwrite: true);
            rename = !File.Exists(lockFile) && File.ReadAllText(target) == "new";

            var link = Path.Combine(directory, "link");
            try
            {
                File.CreateSymbolicLink(link, "probe-target");
                symlinks = new FileInfo(link).LinkTarget == "probe-target";
            }
            catch (Exception failure) when (failure is IOException or UnauthorizedAccessException) { }

            var executable = Path.Combine(directory, "mode");
            File.WriteAllText(executable, "");
            try
            {
                const UnixFileMode plain = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead;
                File.SetUnixFileMode(executable, plain | UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute);
                var set = File.GetUnixFileMode(executable).HasFlag(UnixFileMode.UserExecute);
                File.SetUnixFileMode(executable, plain);
                mode = set && !File.GetUnixFileMode(executable).HasFlag(UnixFileMode.UserExecute);
            }
            catch (Exception failure) when (failure is IOException or UnauthorizedAccessException) { }

            File.WriteAllText(Path.Combine(directory, "CaseProbe"), "");
            caseSensitive = !File.Exists(Path.Combine(directory, "caseprobe"));

            hardLinks = Native.TryLink(target, Path.Combine(directory, "index.link"), out _)
                        && Native.TryGetMetadata(target) is { LinkCount: 2 };
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
        {
            setupFailure = $"Basic file operations failed on the share as the workspace user: {failure.Message}";
        }

        string? cleanupFailure = null;
        try { Directory.Delete(directory, recursive: true); }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
        { cleanupFailure = $"The probe directory {Path.GetFileName(directory)} could not be removed: {failure.Message}"; }
        return new(setupFailure, exclusive, rename, symlinks, mode, caseSensitive, hardLinks, cleanupFailure);
    }

    internal static GitCompatibilityReport Decide(GitCompatibilityObservations observed)
    {
        var notes = new List<string>();
        if (observed.CleanupFailure is { } cleanup) notes.Add(cleanup);
        var refusal = observed.SetupFailure
            ?? (!observed.ExclusiveCreate
                ? "The share does not honour exclusive create (O_EXCL), which git's lock files (index.lock, ref locks) rely on; concurrent git operations could corrupt the repository."
                : !observed.AtomicRename
                    ? "Renaming a file over an existing one did not replace it atomically; git commits every lock file that way."
                    : null);
        if (refusal is not null)
            return new(false, refusal, observed.Symlinks, observed.FileMode, observed.CaseSensitive, observed.HardLinks,
                observed.ExclusiveCreate, observed.AtomicRename, new Dictionary<string, string>(), notes);

        if (!observed.Symlinks) notes.Add("Symbolic links are not stored: git checks them out as small files containing the link target (core.symlinks=false).");
        if (!observed.FileMode) notes.Add("Executable bits are not stored: git ignores mode changes (core.filemode=false).");
        if (!observed.CaseSensitive) notes.Add("File names are case-insensitive: paths that differ only in case cannot coexist (core.ignorecase=true).");
        if (!observed.HardLinks) notes.Add("Hard links are not supported: pnpm and uv copy packages instead of linking them.");
        var config = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["core.symlinks"] = observed.Symlinks ? "true" : "false",
            ["core.filemode"] = observed.FileMode ? "true" : "false",
            ["core.ignorecase"] = observed.CaseSensitive ? "false" : "true"
        };
        return new(true, null, observed.Symlinks, observed.FileMode, observed.CaseSensitive, observed.HardLinks,
            observed.ExclusiveCreate, observed.AtomicRename, config, notes);
    }
}
