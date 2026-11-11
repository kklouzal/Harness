using Harness.Storage;
using Microsoft.Win32.SafeHandles;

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
    bool NoReplaceRename,
    string? CleanupFailure);

/// <summary>
/// Probes a mounted share for the behaviour git depends on. It runs as the workspace user
/// (uid/gid 1654) in a child process the helper starts through <c>setpriv</c>, so a stalled share
/// blocks only that killable child, and results reflect what git in an execution container will see.
/// The probe works in a fresh hidden directory at the share root and removes it afterwards.
///
/// The share's server is the User's, and the child sees every owner's tree: a link or referral it answers for any name would
/// resolve here, as uid 1654, in the helper's mount namespace. So nothing is done by path. Every file is opened with openat2
/// beneath the probe directory's descriptor, on its own mount and following no link, and every other call names one entry of
/// that directory, which the kernel never follows (mkdirat, renameat, renameat2, symlinkat, readlinkat, linkat, unlinkat, fstatat with
/// AT_SYMLINK_NOFOLLOW). No git runs here.
/// </summary>
internal static class GitCompatibilityProbe
{
    internal const string DirectoryPrefix = ".harness-storage-probe-";
    private const string Index = "index", Lock = "index.lock", Link = "link", ModeFile = "mode", Case = "CaseProbe", HardLink = "index.link",
        Staged = "staged", Published = "published";
    private const uint PrivateDirectory = 0x1c0; // 0700
    private const uint PlainFile = 0x1a4; // 0644
    private const uint ExecutableFile = 0x1ed; // 0755
    private const uint UserExecute = 0x40;

    internal static GitCompatibilityReport Run(string shareRoot) => Decide(Observe(shareRoot));

    internal static GitCompatibilityObservations Observe(string shareRoot) => Observe(shareRoot, DirectoryPrefix + Guid.NewGuid().ToString("N"));

    /// <summary>With a fixed <paramref name="name"/>, so a test can stand in for a server that answers it with a link.</summary>
    internal static GitCompatibilityObservations Observe(string shareRoot, string name)
    {
        SafeFileHandle? root = null, directory = null;
        try
        {
            root = Native.OpenBeneath(null, shareRoot, Native.OpenReadOnly | Native.OpenDirectoryFlag);
            if (!Native.TryMakeDirectoryAt(root, name, PrivateDirectory))
                throw new IOException($"{name} already exists.");
            directory = Native.OpenBeneath(root, name, Native.OpenReadOnly | Native.OpenDirectoryFlag);
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
        {
            directory?.Dispose();
            root?.Dispose();
            return new($"The workspace user (uid {RemoteStorageValidation.WorkspaceUid}) cannot create a directory on the share: {failure.Message}",
                false, false, false, false, false, false, false, null);
        }

        using (root!)
        using (directory!)
        {
            bool exclusive = false, rename = false, symlinks = false, mode = false, caseSensitive = false, hardLinks = false,
                noReplace = false;
            string? setupFailure = null;
            try
            {
                // git creates every lock (index.lock, refs/*.lock) with O_CREAT|O_EXCL and commits it
                // by renaming it over the target; both must hold for concurrent git to be safe.
                Create(directory, Index, "old"u8);
                Create(directory, Lock, "new"u8);
                using (var second = Native.TryOpenBeneath(directory, Lock, Native.OpenWriteOnly | Native.OpenCreateExclusive, PlainFile, out _))
                    exclusive = second is null && Exists(directory, Lock);
                Native.RenameAt(directory, Lock, Index);
                rename = !Exists(directory, Lock) && Read(directory, Index) == "new";

                symlinks = Native.TrySymbolicLinkAt("probe-target", directory, Link)
                           && Native.TryReadLinkAt(directory, Link) == "probe-target";

                using (var executable = Native.OpenBeneath(directory, ModeFile, Native.OpenWriteOnly | Native.OpenCreateExclusive, PlainFile))
                    mode = StoresFileMode(executable);

                Create(directory, Case, ""u8);
                caseSensitive = !Exists(directory, "caseprobe");

                hardLinks = Native.TryLinkAt(directory, Index, HardLink)
                            && Native.TryGetMetadataAt(directory, Index) is { LinkCount: 2 };

                // Harness creates every new file without replacing one of the same name (WorkspaceFileSystem.CreateOnlyRename):
                // a RENAME_NOREPLACE rename, or where the filesystem refuses the flag (an NFS client) a hard link.
                Create(directory, Staged, ""u8);
                noReplace = Native.TryRenameNoReplaceAt(directory, Staged, Published);
            }
            catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
            {
                setupFailure = $"Basic file operations failed on the share as the workspace user: {failure.Message}";
            }

            // Only the names the probe made, then the directory: whatever else the server shows there stays, and is reported.
            string? cleanupFailure = null;
            try
            {
                foreach (var entry in new[] { Index, Lock, Link, ModeFile, Case, HardLink, Staged, Published }) Native.TryRemoveFileAt(directory, entry);
                Native.RemoveDirectoryAt(root, name);
            }
            catch (IOException failure) { cleanupFailure = $"The probe directory {name} could not be removed: {failure.Message}"; }
            return new(setupFailure, exclusive, rename, symlinks, mode, caseSensitive, hardLinks, noReplace, cleanupFailure);
        }
    }

    /// <summary>
    /// Whether the executable bit of <paramref name="file"/> can be set and cleared and is kept, as the server reports it. A share
    /// that accepts chmod and keeps no bit (SMB without POSIX extensions or cifsacl), or refuses it (EPERM, EACCES, EOPNOTSUPP),
    /// does not store modes. Any other failure (EIO, ETIMEDOUT, ESTALE from a share that stopped answering) is not an answer about
    /// modes, so it propagates and fails the probe instead of turning into core.filemode=false.
    /// </summary>
    internal static bool StoresFileMode(SafeFileHandle file)
    {
        if (!TrySetMode(file, ExecutableFile)) return false;
        var set = (Native.GetMetadata(file, synchronize: true).Mode & UserExecute) != 0;
        if (!TrySetMode(file, PlainFile)) return false;
        return set && (Native.GetMetadata(file, synchronize: true).Mode & UserExecute) == 0;
    }

    private static bool TrySetMode(SafeFileHandle file, uint mode)
    {
        try { Native.SetMode(file, mode); }
        catch (IOException refused) when (IsModeRefusal(refused))
        {
            return false;
        }
        return true;
    }

    /// <summary>A failed fchmod that answers "this share does not let modes be changed" (EPERM, EACCES, EOPNOTSUPP), as opposed to a failure.</summary>
    internal static bool IsModeRefusal(IOException failure) =>
        failure.HResult is Native.ErrorNotPermitted or Native.ErrorAccessDenied or Native.ErrorNotSupported;

    private static void Create(SafeFileHandle directory, string name, ReadOnlySpan<byte> content)
    {
        using var file = Native.OpenBeneath(directory, name, Native.OpenWriteOnly | Native.OpenCreateExclusive, PlainFile);
        if (!content.IsEmpty) RandomAccess.Write(file, content, 0);
    }

    private static string Read(SafeFileHandle directory, string name)
    {
        using var file = Native.OpenBeneath(directory, name, Native.OpenReadOnly);
        var buffer = new byte[16];
        return System.Text.Encoding.UTF8.GetString(buffer, 0, RandomAccess.Read(file, buffer, 0));
    }

    // As stat would answer: the server decides, not the client's cache.
    private static bool Exists(SafeFileHandle directory, string name) => Native.TryGetMetadataAt(directory, name, synchronize: true) is not null;

    internal static GitCompatibilityReport Decide(GitCompatibilityObservations observed)
    {
        var notes = new List<string>();
        if (observed.CleanupFailure is { } cleanup) notes.Add(cleanup);
        var refusal = observed.SetupFailure
            ?? (!observed.ExclusiveCreate
                ? "The share does not honour exclusive create (O_EXCL), which git's lock files (index.lock, ref locks) rely on; concurrent git operations could corrupt the repository."
                : !observed.AtomicRename
                    ? "Renaming a file over an existing one did not replace it atomically; git commits every lock file that way."
                    : !observed.NoReplaceRename && !observed.HardLinks
                        ? "The share supports neither renaming without replacing (RENAME_NOREPLACE, which the Linux NFS client lacks) nor hard links, so Harness cannot create a file there without the risk of replacing one another writer just created: every new file (file_create, attachments, node_copy, the worktree's .gitignore) would fail."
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
