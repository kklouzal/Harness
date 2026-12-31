using System.Buffers;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Harness.Storage;
using Microsoft.Win32.SafeHandles;

internal static class WorkspaceFileSystem
{
    private const long OpenAt2SystemCall = 437;
    private const int OWriteOnly = LinuxOpenFlags.WriteOnly;
    private const int OCreate = LinuxOpenFlags.Create;
    private const int OExclusive = LinuxOpenFlags.Exclusive;
    private const int ONonBlock = LinuxOpenFlags.NonBlock;
    private static readonly int ODirectory = LinuxOpenFlags.Directory;
    private static readonly int ONoFollow = LinuxOpenFlags.NoFollow;
    private const int OCloexec = LinuxOpenFlags.CloseOnExec;
    private const int OPath = LinuxOpenFlags.PathOnly;
    private const uint RenameNoReplace = 0x01;
    private const int AtRemoveDirectory = 0x200;
    private const int AtEmptyPath = 0x1000;
    private const int AtSymlinkNoFollow = 0x100;
    private const int AtStatxForceSync = 0x2000;
    private const uint StatxType = 0x0001;
    private const uint StatxSize = 0x0200;
    private const uint StatxBlocks = 0x0400;
    private const ushort DirectoryFileType = 0x4000;
    private const ushort SymbolicLinkFileType = 0xa000;
    private const uint StatxMode = 0x0002;
    private const uint StatxNlink = 0x0004;
    private const ushort OwnerExecute = 0x40;
    private const uint StatxUid = 0x0008;
    private const uint StatxModificationTime = 0x0040;
    private const uint StatxChangeTime = 0x0080;
    private const uint StatxInode = 0x0100;
    private const uint StatxMountId = 0x1000;
    private const ushort FileTypeMask = 0xf000;
    private const ushort RegularFileType = 0x8000;
    private const int ErrorNotPermitted = 1;
    private const int ErrorNotFound = 2;
    private const int ErrorIO = 5;
    private const int ErrorPermissionDenied = 13;
    private const int ErrorBusy = 16;
    private const int ErrorAlreadyExists = 17;
    private const int ErrorCrossDevice = 18;
    private const int ErrorNotDirectory = 20;
    private const int ErrorIsDirectory = 21;
    private const int ErrorInvalidArgument = 22;
    private const int ErrorNoSpace = 28;
    private const int ErrorReadOnlyFileSystem = 30;
    private const int ErrorTooManyLinks = 31;
    private const int ErrorNameTooLong = 36;
    private const int ErrorDirectoryNotEmpty = 39;
    private const int ErrorSymlinkLoop = 40;
    private const int ErrorStaleHandle = 116;
    private const int ErrorQuotaExceeded = 122;
    private const ulong ResolveNoCrossDevice = 0x01;
    private const ulong ResolveNoMagicLinks = 0x02;
    private const ulong ResolveNoSymbolicLinks = 0x04;
    private const ulong ResolveBeneath = 0x08;

    // The owner root is operator configuration plus a validated UUID and may itself be reached through a
    // symlink. It must already exist: creating it here could hide an unmounted store. Once opened, all
    // agent-controlled names are resolved relative to owned fds.
    internal static DirectoryHandle OpenAgentWorkspace(string root, Guid agentId)
    {
        RequireLinux();
        using var parent = new DirectoryHandle(OpenHandle(root, OPath | ODirectory | OCloexec), ".");
        return parent.EnsureDirectory(agentId.ToString("D"), "workspace");
    }

    // Sandbox policy rules (ExecSandbox managed fallback): an absolute directory
    // whose every component is a plain directory, never a symbolic/magic link.
    internal static SafeFileHandle OpenDirectoryWithoutLinks(string absolutePath)
    {
        RequireLinux();
        if (!Path.IsPathFullyQualified(absolutePath) || absolutePath.Length < 2)
            throw new IOException("Sandbox directory path must be absolute.");
        using var root = OpenHandle("/", OPath | ODirectory | OCloexec);
        return OpenAt2Handle(root, absolutePath[1..], OPath | ODirectory | OCloexec, 0,
            preventMountTraversal: false);
    }

    // Fixed execution-root layout components beneath the operator-configured
    // root (ExecutionRootLayout). Each is resolved on an owned fd with symbolic
    // and magic links refused; a missing component is an IOException.
    internal static DirectoryHandle OpenExistingDirectoryChain(string root, IReadOnlyList<string> segments)
    {
        RequireLinux();
        var current = new DirectoryHandle(OpenHandle(root, OPath | ODirectory | OCloexec), ".");
        try
        {
            foreach (var segment in segments)
            {
                var next = current.OpenExistingDirectory(segment);
                current.Dispose();
                current = next;
            }
            return current;
        }
        catch { current.Dispose(); throw; }
    }

    /// <summary>
    /// The mount points at or beneath <paramref name="path"/>, from <c>/proc/self/mountinfo</c> lines (proc(5): field 5, with
    /// space, tab, newline and backslash octal-escaped). <see cref="DirectoryHandle.DeleteTree"/> crosses mounts, so a caller
    /// removing a tree that may hold a share asks this first.
    /// </summary>
    internal static IEnumerable<string> MountPointsBeneath(string path, IEnumerable<string> mountInfoLines)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        foreach (var line in mountInfoLines)
        {
            var fields = line.Split(' ');
            if (fields.Length < 5) continue;
            var mount = fields[4].Replace("\\040", " ", StringComparison.Ordinal).Replace("\\011", "\t", StringComparison.Ordinal)
                .Replace("\\012", "\n", StringComparison.Ordinal).Replace("\\134", "\\", StringComparison.Ordinal);
            if (mount == root || mount.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal)) yield return mount;
        }
    }

    /// <summary>Removes a tree beneath a workspace, confined like every other workspace operation. A missing one is nothing to do.</summary>
    internal static void DeleteTreeIfExists(string workspace, string relativePath)
    {
        DirectoryHandle parent;
        try { parent = OpenParent(workspace, relativePath, createParents: false); }
        catch (IOException exception) when (IsMissingPath(exception)) { return; }
        using (parent) parent.DeleteTree(parent.FileName);
    }

    /// <summary>
    /// Removes the entry at <paramref name="path"/> and everything beneath it (<see cref="DirectoryHandle.DeleteTree"/>):
    /// no link at or below the entry is followed (a link is unlinked, never its target), and read-only
    /// directories are made owner-writable through their own descriptors first. The parent path is
    /// resolved as given, so it must be the caller's own. A missing parent or entry is nothing to do.
    /// </summary>
    internal static void DeleteTreeAt(string path)
    {
        RequireLinux();
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var parentPath = Path.GetDirectoryName(full) ?? throw new IOException("A tree to delete has no parent directory.");
        DirectoryHandle parent;
        try { parent = new DirectoryHandle(OpenHandle(parentPath, OPath | ODirectory | OCloexec), "."); }
        catch (WorkspaceIOException exception) when (exception.NativeErrorCode == ErrorNotFound) { return; }
        using (parent) parent.DeleteTree(Path.GetFileName(full));
    }

    /// <summary>
    /// Deletes everything beneath <paramref name="path"/> this user may delete. False means directories it does not own remain, as an
    /// owner's root-owned skeleton does (docs/remote-storage.md "Workspace layout"), and nothing else: any other failure throws.
    /// </summary>
    internal static bool DeleteOwnTreeAt(string path)
    {
        RequireLinux();
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var parentPath = Path.GetDirectoryName(full) ?? throw new IOException("A tree to delete has no parent directory.");
        DirectoryHandle parent;
        try { parent = new DirectoryHandle(OpenHandle(parentPath, OPath | ODirectory | OCloexec), "."); }
        catch (WorkspaceIOException exception) when (exception.NativeErrorCode == ErrorNotFound) { return true; }
        using (parent) return parent.DeleteOwnTree(Path.GetFileName(full));
    }

    private static SafeFileHandle OpenOrCreateDirectory(SafeFileHandle parent, string name)
    {
        ValidateEntryName(name);
        try
        {
            return OpenAt2Handle(parent, name, OPath | ODirectory | ONoFollow | OCloexec, 0,
                preventMountTraversal: false);
        }
        catch (WorkspaceIOException exception) when (exception.NativeErrorCode == ErrorNotFound)
        {
            if (MkdirAt(parent, name, Convert.ToUInt32("777", 8)) != 0)
            {
                var error = Marshal.GetLastPInvokeError();
                if (error != ErrorAlreadyExists)
                    throw NativeIOException("Could not create workspace directory", error);
            }
            return OpenAt2Handle(parent, name, OPath | ODirectory | ONoFollow | OCloexec, 0,
                preventMountTraversal: false);
        }
    }

    private static void ValidateEntryName(string name)
    {
        if (name is "" or "." or ".." || name.Contains(Path.DirectorySeparatorChar)
            || name.Contains('\0'))
            throw new IOException("Workspace entry name is invalid.");
    }

    // A Linux file name is bytes, and one that is not UTF-8 is legal (an archive with legacy names, or a name chosen to be
    // awkward). .NET turns such bytes into U+FFFD, which names nothing, so a walk would take the entry for a removed one: a
    // tree would never be empty enough to delete, an import would lose the file, and a planted hard link would be passed
    // over. EnumerateEntryNames therefore keeps each byte that does not decode as one unpaired surrogate (U+DC80-U+DCFF for
    // 0x80-0xFF, which UTF-8 never decodes to), and NativeName turns it back. A path from outside never holds one
    // (NormalizeRelativePath), and a name shown or stored goes through TextBounds. GitEngine keeps the paths it hands back
    // to git the same way.
    internal static string EntryName(ReadOnlySpan<byte> name)
    {
        var text = new StringBuilder(name.Length);
        while (!name.IsEmpty)
        {
            if (Rune.DecodeFromUtf8(name, out var rune, out var consumed) == OperationStatus.Done) text.Append(rune);
            else foreach (var value in name[..consumed]) text.Append((char)(0xDC00 | value));
            name = name[consumed..];
        }
        return text.ToString();
    }

    // The bytes of an entry name or relative path, with at least one NUL after them.
    internal static byte[] NativeName(string name)
    {
        // An escaped byte counts as U+FFFD's three here, so the array is never too short; what is left over stays NUL.
        var bytes = new byte[Encoding.UTF8.GetByteCount(name) + 1];
        var length = 0;
        for (var index = 0; index < name.Length;)
        {
            if (Rune.DecodeFromUtf16(name.AsSpan(index), out var rune, out var consumed) == OperationStatus.Done && rune.Value != 0)
                length += rune.EncodeToUtf8(bytes.AsSpan(length));
            else if (name[index] is >= '\uDC80' and <= '\uDCFF') bytes[length++] = (byte)name[index];
            else throw new IOException("Workspace entry name is invalid.");
            index += consumed;
        }
        return bytes;
    }

    internal static DirectoryHandle OpenParent(
        string workspace,
        string relativePath,
        bool createParents)
    {
        var normalized = NormalizeRelativePath(relativePath, workspace, allowWorkspaceRoot: false);
        var fileName = Path.GetFileName(normalized);
        if (fileName is "" or "." or "..")
            throw new IOException("Workspace file name is invalid.");
        var parent = Path.GetDirectoryName(normalized);
        return new(OpenDirectory(
            workspace, string.IsNullOrEmpty(parent) ? "." : parent, createParents), fileName);
    }

    internal static SafeFileHandle OpenDirectory(
        string workspace,
        string relativePath,
        bool create = false)
    {
        RequireLinux();
        var normalized = NormalizeRelativePath(relativePath, workspace, allowWorkspaceRoot: true);
        var current = OpenWorkspace(workspace);
        if (normalized == ".") return current;

        try
        {
            foreach (var component in normalized.Split(Path.DirectorySeparatorChar))
            {
                SafeFileHandle next;
                try
                {
                    next = OpenAt2Handle(
                        current, component, OPath | ODirectory | OCloexec, mode: 0);
                }
                catch (WorkspaceIOException exception) when (
                    create && exception.NativeErrorCode == ErrorNotFound)
                {
                    if (MkdirAt(current, component, Convert.ToUInt32("777", 8)) != 0)
                    {
                        var error = Marshal.GetLastPInvokeError();
                        if (error != ErrorAlreadyExists)
                            throw NativeIOException("Could not create workspace directory", error);
                    }
                    next = OpenAt2Handle(
                        current, component, OPath | ODirectory | OCloexec, mode: 0);
                }

                current.Dispose();
                current = next;
            }
            return current;
        }
        catch
        {
            current.Dispose();
            throw;
        }
    }

    internal static FileStream OpenFileForRead(string relativePath, string workspace)
    {
        using var parent = OpenParent(workspace, relativePath, createParents: false);
        return parent.OpenFileForRead();
    }

    // A missing final file or intermediate directory (ENOENT, or ENOTDIR for a file used
    // as a directory) as opposed to a confinement, symlink or permission refusal.
    internal static bool IsMissingPath(IOException exception) =>
        exception is WorkspaceIOException { NativeErrorCode: ErrorNotFound or ErrorNotDirectory };

    internal static bool IsPermissionDenied(IOException exception) =>
        exception is WorkspaceIOException { NativeErrorCode: ErrorPermissionDenied };

    // A full file system or quota. A stream reports the errno as its HResult.
    internal static bool IsOutOfSpace(IOException exception) =>
        exception is WorkspaceIOException { NativeErrorCode: ErrorNoSpace or ErrorQuotaExceeded } or { HResult: ErrorNoSpace or ErrorQuotaExceeded };

    // A create-only publication refused because the name exists (EEXIST).
    internal static bool IsAlreadyExists(IOException exception) =>
        exception is WorkspaceIOException { NativeErrorCode: ErrorAlreadyExists };

    // A symlink final or intermediate component refused by RESOLVE_NO_SYMLINKS.
    internal static bool IsSymbolicLinkRefusal(IOException exception) =>
        exception is WorkspaceIOException { NativeErrorCode: ErrorSymlinkLoop };

    // A refused rename whose errno means the kernel or the server did not perform it (or, for EINVAL and the lookup
    // before TryMoveTo's fallback, that no rename was issued). The errnos of a transport that gave up waiting
    // (ETIMEDOUT, EINTR, EAGAIN, ENOTCONN and the like) are not here: the server may still have performed the request.
    // EIO is, although it can follow a request the server performed: a soft mount (SMB's default) reports it for a
    // request that timed out, and a hard NFS mount for one it had sent when the network became unreachable
    // (fatal_neterrors, the Linux client's default). That is why a caller also has to observe the entry unmoved before it
    // acts on this (ManagedAttachmentRetirements.Capture).
    internal static bool IsDefiniteRenameFailure(IOException exception) =>
        exception is WorkspaceIOException
        {
            NativeErrorCode: ErrorNotPermitted or ErrorIO or ErrorPermissionDenied or ErrorBusy or ErrorCrossDevice
                or ErrorNotDirectory or ErrorIsDirectory or ErrorInvalidArgument or ErrorNoSpace or ErrorReadOnlyFileSystem
                or ErrorTooManyLinks or ErrorNameTooLong or ErrorDirectoryNotEmpty or ErrorSymlinkLoop or ErrorStaleHandle
                or ErrorQuotaExceeded
        };

    /// <summary>
    /// What a file's identity is for detecting that it was replaced, moved or written: its device and inode, type, size,
    /// and modification and change times. A replacement is another inode; a write updates the modification time and a
    /// rename, link, chmod or write the change time. Whether an update in the same clock tick as the last one reads as a
    /// change depends on timestamp granularity: Linux 6.13 and later give local filesystems fine-grained times once a time
    /// has been read, as this identity does; for a share the server's filesystem decides.
    /// </summary>
    internal readonly record struct EntryIdentity(uint DeviceMajor, uint DeviceMinor, ulong Inode, ushort Type, ulong Size,
        long ModificationSeconds, uint ModificationNanoseconds, long ChangeSeconds, uint ChangeNanoseconds);

    /// <summary>The identity of an open file, as its server has it now (<see cref="EntryIdentity"/>).</summary>
    internal static EntryIdentity Identity(FileStream stream) =>
        ReadIdentity(stream.SafeFileHandle, "", AtEmptyPath) ?? throw new IOException("An open file reported no identity.");

    // statx with AT_STATX_FORCE_SYNC: a network filesystem asks its server instead of answering from its attribute cache.
    // Null when the name is absent; an identity the kernel did not fully report proves nothing and fails.
    private static EntryIdentity? ReadIdentity(SafeFileHandle handle, string name, int flags)
    {
        const uint requested = StatxType | StatxSize | StatxModificationTime | StatxChangeTime | StatxInode;
        if (Statx(handle, name, flags | AtStatxForceSync, requested, out var metadata) != 0)
        {
            var error = Marshal.GetLastPInvokeError();
            if (name.Length > 0 && error is ErrorNotFound or ErrorNotDirectory) return null;
            throw NativeIOException("Could not inspect the identity of a workspace entry", error);
        }
        if ((metadata.Mask & requested) != requested)
            throw new IOException("The filesystem did not report the identity of a workspace entry.");
        return new(metadata.DeviceMajor, metadata.DeviceMinor, metadata.Inode, (ushort)(metadata.Mode & FileTypeMask),
            metadata.Size, metadata.ModificationSeconds, metadata.ModificationNanoseconds, metadata.ChangeSeconds,
            metadata.ChangeNanoseconds);
    }

    internal static DirectoryHandle? OpenParentIfExists(string workspace, string relativePath)
    {
        try { return OpenParent(workspace, relativePath, createParents: false); }
        catch (WorkspaceIOException exception) when (exception.NativeErrorCode == ErrorNotFound) { return null; }
    }

    internal const string RetirementDirectoryName = ".harness-retirements";

    // Service-owned retirement storage is outside every GUID agent workspace.
    // Refuse an existing directory with different ownership/permissions rather
    // than adopting or changing it. Each component is resolved on an owned fd.
    internal static DirectoryHandle OpenRetirementDestination(string root, Guid attachmentId, string fileName)
    {
        RequireLinux();
        using var workspace = OpenWorkspace(root);
        return OpenRetirementDirectory(workspace, attachmentId, fileName, privateMode: true);
    }

    /// <summary>
    /// Mode 0700 for a private service directory. S_ISGID is the one other bit allowed: a directory inherits it from a
    /// setgid parent (shared NFS/SMB storage, setgid temporary roots), and it only decides the group new entries get,
    /// never who can open the directory. Harness sets 0700 exactly on directories it creates, but accepts the bit on
    /// existing ones instead of clearing it: storage that forces it would make a repair fail on every use, and the
    /// permission bits and owner, which keep the directory private, are checked exactly. Setuid and sticky still fail.
    /// </summary>
    internal static bool IsOwnerOnlyDirectoryMode(uint mode) => (mode & 0x0fff & ~SetGroupIdBit) == 0x1c0;

    private const uint SetGroupIdBit = 0x400;

    private static DirectoryHandle OpenRetirementDirectory(SafeFileHandle root, Guid attachmentId, string fileName,
        bool privateMode)
    {
        SafeFileHandle? current = null;
        try
        {
            foreach (var component in new[] { RetirementDirectoryName, attachmentId.ToString("D") })
            {
                var parent = current ?? root;
                var created = MkdirAt(parent, component, 0x1c0) == 0;
                if (!created)
                {
                    var error = Marshal.GetLastPInvokeError();
                    if (error != ErrorAlreadyExists)
                        throw NativeIOException("Could not create private attachment retirement directory", error);
                }
                var next = OpenAt2Handle(parent, component, OPath | ODirectory | OCloexec, 0);
                try
                {
                    // A setgid parent (common on shared storage) makes mkdirat's 0700 a 02700: set exactly 0700.
                    if (created && Chmod(DescriptorPath(next), 0x1c0) != 0)
                        throw NativeIOException("Could not set the private attachment retirement directory's mode");
                    const uint requested = StatxType | StatxMode | StatxUid;
                    if (Statx(next, "", AtEmptyPath, requested, out var metadata) != 0)
                        throw NativeIOException("Could not inspect private attachment retirement directory");
                    if ((metadata.Mask & StatxType) == 0 || (metadata.Mode & FileTypeMask) != 0x4000)
                        throw new IOException("Attachment retirement directory must be a directory.");
                    if (privateMode && ((metadata.Mask & requested) != requested
                        || !IsOwnerOnlyDirectoryMode(metadata.Mode) || metadata.Uid != GetEffectiveUserId()))
                        throw new IOException("Attachment retirement directory must be service-owned mode 0700.");
                }
                catch { next.Dispose(); throw; }
                current?.Dispose();
                current = next;
            }
            return new DirectoryHandle(current!, fileName);
        }
        catch { current?.Dispose(); throw; }
    }

    // Publication staging. A prepared file is published by renameat2 from its source name (or, for a
    // new file where the filesystem refuses RENAME_NOREPLACE, by a hard link; CreateOnlyRename), so
    // that name must stay out of reach of every workspace writer until the rename: a temporary
    // name inside the execution root can be replaced by a sandboxed command between the last
    // check and the rename, publishing other bytes under a result that reports the prepared ones.
    // The staging directory is therefore a sibling of the execution root, created by the service:
    // <root>/.harness-staging for an agent workspace, projects/<p>/worktrees/.harness-staging for a
    // worktree. No sandbox policy grants either parent (agent roots grant only <root>/<agent>,
    // worktree policies only paths beneath worktrees/<c>, repo.git, caches), so sandboxed commands,
    // language servers, checks and browsers can neither list, read nor change it. The sibling is on
    // the root's own mount in every supported layout (one workspace volume; a remote share mounted
    // at projects/<p>); a root that is itself a separate mount is refused at the rename (EXDEV)
    // instead of falling back to an unprotected name.
    internal const string PublicationStagingDirectoryName = ".harness-staging";
    private static readonly TimeSpan AbandonedStagingAge = TimeSpan.FromHours(24);
    private const int MaximumAbandonedStagingRemovals = 64;

    internal static DirectoryHandle OpenPublicationStaging(string workspace)
    {
        RequireLinux();
        var fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspace));
        var parentPath = Path.GetDirectoryName(fullPath)
                         ?? throw new IOException("Workspace path has no parent directory for publication staging.");
        using var parent = OpenHandle(parentPath, OPath | ODirectory | OCloexec);
        if (MkdirAt(parent, PublicationStagingDirectoryName, 0x1c0) != 0)
        {
            var error = Marshal.GetLastPInvokeError();
            if (error != ErrorAlreadyExists)
                throw NativeIOException("Could not create the publication staging directory", error);
        }
        // No link and no mount crossing: the directory is a plain child on the parent's mount.
        var staging = new DirectoryHandle(
            OpenAt2Handle(parent, PublicationStagingDirectoryName, OPath | ODirectory | ONoFollow | OCloexec, 0), ".");
        try
        {
            staging.RemoveAbandonedStagingFiles();
            return staging;
        }
        catch { staging.Dispose(); throw; }
    }

    internal static string NewStagingName() => $"{Guid.NewGuid():N}.tmp";

    // A refused rename because source and destination are on different mounts.
    internal static bool IsCrossMountPublication(IOException exception) =>
        exception is WorkspaceIOException { NativeErrorCode: ErrorCrossDevice };

    internal const string CrossMountPublicationMessage =
        "Files are published by an atomic rename from a protected staging directory beside the execution root, " +
        "and that directory is on a different mount than the destination. A workspace or worktree that is its own " +
        "mount point is not a supported storage layout; mount the whole workspace volume (or a project share at " +
        "projects/<project-id>) instead. No file was changed.";

    internal static async Task<CreatedFile> CreateNewFileAsync(
        string relativePath,
        string workspace,
        ReadOnlyMemory<byte> content,
        CancellationToken cancellationToken)
    {
        var parent = OpenParent(workspace, relativePath, createParents: true);
        DirectoryHandle staging;
        try { staging = OpenPublicationStaging(workspace); }
        catch { parent.Dispose(); throw; }
        using (staging)
        {
            var temporaryName = NewStagingName();
            try
            {
                await using (var stream = staging.CreateNewFile(temporaryName))
                {
                    await stream.WriteAsync(content, cancellationToken);
                    await stream.FlushAsync(cancellationToken);
                }
                parent.PublishFrom(staging, temporaryName, overwrite: false);
                return new CreatedFile(parent);
            }
            catch (Exception operationFailure)
            {
                try { CleanupTemporaryFile(staging, temporaryName, operationFailure); }
                finally { parent.Dispose(); }
                throw;
            }
        }
    }

    private static void EnsureNewFile(DirectoryHandle parent, string fileName, ReadOnlySpan<byte> content, string workspace)
    {
        using var staging = OpenPublicationStaging(workspace);
        var temporaryName = NewStagingName();
        var published = false;
        try
        {
            using (var stream = staging.CreateNewFile(temporaryName))
            {
                stream.Write(content);
                stream.Flush();
            }
            try { parent.PublishFrom(staging, temporaryName, fileName, overwrite: false); published = true; }
            catch (WorkspaceIOException exception) when (exception.NativeErrorCode == ErrorAlreadyExists) { }
        }
        catch (Exception operationFailure)
        {
            CleanupTemporaryFile(staging, temporaryName, operationFailure);
            throw;
        }
        CleanupTemporaryFile(staging, temporaryName, published: published);
    }

    internal static void CleanupTemporaryFile(DirectoryHandle directory, string temporaryName,
        Exception? operationFailure = null, bool published = false)
    {
        // A successful rename consumed the owned staging name. Anything now
        // occupying it was created by another writer and is not ours to unlink.
        if (published) return;
        try { directory.TryDeleteFile(temporaryName); }
        catch (Exception cleanupFailure) when (cleanupFailure is IOException or UnauthorizedAccessException)
        {
            var message = $"File operation did not complete, but cleanup of owned temporary file '{temporaryName}' failed. Inspect the file and temporary artifact before retrying; no rollback is being claimed.";
            var cause = operationFailure is null ? cleanupFailure : new AggregateException(operationFailure, cleanupFailure);
            if (operationFailure is OperationCanceledException cancelled)
                throw new OperationCanceledException(message, cause, cancelled.CancellationToken);
            throw new IOException(message, cause);
        }
    }

    internal static bool TryDeleteFileAndEmptyParent(string relativePath, string workspace)
    {
        try
        {
            var normalized = NormalizeRelativePath(relativePath, workspace, allowWorkspaceRoot: false);
            using (var parent = OpenParent(workspace, normalized, createParents: false))
                parent.TryDeleteFile(parent.FileName);

            var parentRelative = Path.GetDirectoryName(normalized);
            if (string.IsNullOrEmpty(parentRelative) || parentRelative == ".") return true;
            var parentName = Path.GetFileName(parentRelative);
            var grandparentRelative = Path.GetDirectoryName(parentRelative) ?? ".";
            using var grandparent = new DirectoryHandle(
                OpenDirectory(workspace, grandparentRelative), parentName);
            grandparent.TryDeleteEmptyDirectory(parentName);
            return true;
        }
        catch (WorkspaceIOException exception) when (exception.NativeErrorCode == ErrorNotFound)
        {
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    // Only an already durably captured managed copy permits this call. Remove
    // its empty GUID directory, never the original file name or a new file.
    internal static void PruneEmptyFileParent(string relativePath, string workspace)
    {
        var normalized = NormalizeRelativePath(relativePath, workspace, allowWorkspaceRoot: false);
        var parentRelative = Path.GetDirectoryName(normalized);
        if (string.IsNullOrEmpty(parentRelative) || parentRelative == ".") return;
        try
        {
            using var area = new DirectoryHandle(OpenDirectory(workspace,
                Path.GetDirectoryName(parentRelative) ?? "."), Path.GetFileName(parentRelative));
            _ = area.TryDeleteEmptyDirectory(area.FileName); // ENOTEMPTY is preserved, not cleanup failure.
        }
        catch (WorkspaceIOException exception) when (exception.NativeErrorCode == ErrorNotFound) { }
    }

    internal enum EntryKind { Missing, Directory, RegularFile, SymbolicLink, Other }

    /// <summary>
    /// One entry's own metadata (never a symbolic link's target); <c>Executable</c> is the owner's execute bit,
    /// <c>LinkCount</c> the number of hard links to the inode.
    /// </summary>
    internal readonly record struct EntryInfo(EntryKind Kind, long Size, long AllocatedBytes, bool Executable = false,
        long LinkCount = 1);

    /// <summary>Allocated bytes and entries beneath a tree; Truncated when the entry bound stopped the walk.</summary>
    internal readonly record struct TreeUsage(long AllocatedBytes, long Entries, bool Truncated);

    // Size of a regular file named by a root-relative path; null for anything else (missing,
    // a symbolic link at any component, a directory or special file). Never follows links.
    internal static long? TryGetRegularFileSize(string workspace, string relativePath)
    {
        try
        {
            using var parent = OpenParent(workspace, relativePath, createParents: false);
            var info = parent.Inspect(parent.FileName);
            return info.Kind == EntryKind.RegularFile ? info.Size : null;
        }
        catch (IOException) { return null; }
    }

    /// <summary>Whether there is a folder, reached without a symbolic link, that has anything in it.</summary>
    internal static bool HasEntries(string workspace, string relativePath)
    {
        try
        {
            using var folder = OpenExistingDirectoryChain(workspace, relativePath.Split('/'));
            return folder.EnumerateEntryNames().Any();
        }
        catch (IOException) { return false; }
    }

    /// <summary>When the regular file was last written, renamed or otherwise changed, or null when there is none.</summary>
    internal static DateTime? TryGetRegularFileChange(string workspace, string relativePath)
    {
        try
        {
            using var parent = OpenParent(workspace, relativePath, createParents: false);
            return parent.Identity() is { Type: RegularFileType } file
                ? DateTime.UnixEpoch.AddSeconds(file.ChangeSeconds).AddTicks(file.ChangeNanoseconds / 100) : null;
        }
        catch (IOException) { return null; }
    }

    internal sealed class DirectoryHandle(SafeFileHandle handle, string fileName) : IDisposable
    {
        private readonly SafeFileHandle _handle = handle;

        internal string FileName { get; } = fileName;

        // Setup historically permits mounted reserved directories. Preserve that
        // envelope while rejecting symbolic/magic links at each owned component.
        internal DirectoryHandle EnsureDirectory(string name, string label)
        {
            try { return new(OpenOrCreateDirectory(_handle, name), "."); }
            catch (WorkspaceIOException exception) when (
                exception.NativeErrorCode is ErrorSymlinkLoop or ErrorNotDirectory)
            {
                throw new InvalidOperationException(
                    $"Derived agent {label} path must not be a symbolic link or reparse point, and must be a directory.", exception);
            }
        }

        // Existing directories only: never creates, follows or adopts a link.
        internal DirectoryHandle OpenExistingDirectory(string name)
        {
            ValidateEntryName(name);
            return new(OpenAt2Handle(_handle, name, OPath | ODirectory | ONoFollow | OCloexec, 0,
                preventMountTraversal: false), ".");
        }

        internal DirectoryHandle? TryOpenExistingDirectory(string name)
        {
            try { return OpenExistingDirectory(name); }
            catch (WorkspaceIOException exception) when (exception.NativeErrorCode == ErrorNotFound) { return null; }
        }

        // A remote project's retirement quarantine, opened on its worktrees directory (the share). A share's
        // modes and owners are the mount's (SMB dir_mode, uid) or the server's mapping (NFS squashing), so they
        // prove nothing; like the publication staging beside it, it is private because no sandbox policy grants
        // worktrees/ itself. No link is followed and no mount crossed below this directory.
        internal DirectoryHandle OpenShareRetirementDestination(Guid attachmentId, string fileName) =>
            OpenRetirementDirectory(_handle, attachmentId, fileName, privateMode: false);

        /// <summary>The identity of this handle's entry (<see cref="FileName"/>, not followed), or null when absent.</summary>
        internal EntryIdentity? Identity() => Identity(FileName);

        /// <summary>The identity of an entry of this directory (not followed; "." is the directory itself), or null when absent.</summary>
        internal EntryIdentity? Identity(string name) => ReadIdentity(_handle, name, AtSymlinkNoFollow);

        // Asks a network filesystem's server for this directory's attributes. When its entries changed there, the client
        // notices (NFS: a new change attribute) and looks its names up again rather than trusting cached ones. The times
        // are requested because the Linux NFS client asks its server only for attributes that can change: with the type
        // alone, statx answers from the client's cache whatever the sync flag says.
        internal void Revalidate()
        {
            if (Statx(_handle, "", AtEmptyPath | AtStatxForceSync, StatxType | StatxModificationTime | StatxChangeTime, out _) != 0)
                throw NativeIOException("Could not revalidate a workspace directory");
        }

        // The mount this directory is on. renameat2 never moves an entry between mounts (EXDEV), even of one
        // filesystem, so equal mount IDs are what a rename between two directories needs.
        internal ulong MountId()
        {
            if (Statx(_handle, "", AtEmptyPath, StatxMountId, out var metadata) != 0)
                throw NativeIOException("Could not inspect the mount of a workspace directory");
            if ((metadata.Mask & StatxMountId) == 0)
                throw new IOException("The kernel did not report the mount of a workspace directory.");
            return metadata.MountId;
        }

        // The caller keeps this descriptor alive through lazy enumeration. The
        // kernel fd link names the pinned directory even if its public path moves.
        // Names that are not UTF-8 keep their bytes (EntryName).
        internal IEnumerable<string> EnumerateEntryNames()
        {
            var stream = OpenDirectoryStream(DescriptorPath(_handle));
            if (stream == 0)
            {
                var error = Marshal.GetLastPInvokeError();
                throw error == ErrorPermissionDenied
                    ? new UnauthorizedAccessException("A workspace directory cannot be listed: its mode refuses reading.")
                    : NativeIOException("Could not list a workspace directory", error);
            }
            try
            {
                while (true)
                {
                    var entry = ReadDirectoryStream(stream);
                    if (entry == 0)
                    {
                        var error = Marshal.GetLastPInvokeError();
                        if (error != 0) throw NativeIOException("Could not list a workspace directory", error);
                        yield break;
                    }
                    if (ListedName(entry) is { } name) yield return name;
                }
            }
            finally { _ = CloseDirectoryStream(stream); }
        }

        // struct dirent on every 64-bit Linux: d_reclen (u16) at 16, d_name (NUL-terminated) at 19. Null for "." and "..".
        private static string? ListedName(nint entry)
        {
            const int recordLengthOffset = 16, nameOffset = 19;
            var bytes = new byte[(ushort)Marshal.ReadInt16(entry, recordLengthOffset) - nameOffset];
            Marshal.Copy(entry + nameOffset, bytes, 0, bytes.Length);
            var name = bytes.AsSpan(0, bytes.AsSpan().IndexOf((byte)0));
            return name.SequenceEqual("."u8) || name.SequenceEqual(".."u8) ? null : EntryName(name);
        }

        // statx relative to this descriptor with AT_SYMLINK_NOFOLLOW: a link reports itself.
        internal EntryInfo Inspect(string name)
        {
            ValidateEntryName(name);
            if (Statx(_handle, name, AtSymlinkNoFollow, StatxType | StatxMode | StatxSize | StatxBlocks | StatxNlink,
                    out var metadata) != 0)
            {
                var error = Marshal.GetLastPInvokeError();
                if (error is ErrorNotFound or ErrorNotDirectory) return new(EntryKind.Missing, 0, 0);
                throw NativeIOException("Could not inspect workspace entry", error);
            }
            if ((metadata.Mask & StatxType) == 0)
                throw new IOException("Workspace entry type was not reported.");
            var kind = (metadata.Mode & FileTypeMask) switch
            {
                RegularFileType => EntryKind.RegularFile,
                DirectoryFileType => EntryKind.Directory,
                SymbolicLinkFileType => EntryKind.SymbolicLink,
                _ => EntryKind.Other
            };
            var size = (metadata.Mask & StatxSize) != 0 ? checked((long)metadata.Size) : 0;
            var allocated = (metadata.Mask & StatxBlocks) != 0 ? checked((long)metadata.Blocks * 512) : size;
            var links = (metadata.Mask & StatxNlink) != 0 ? metadata.Nlink : 1;
            return new(kind, size, allocated, (metadata.Mask & StatxMode) != 0 && (metadata.Mode & OwnerExecute) != 0,
                links);
        }

        // Removes an entry and everything beneath it on owned descriptors: directories are
        // opened without following links, so a link is removed itself, never its target.
        internal void DeleteTree(string name, int depth = 0)
        {
            var info = Inspect(name);
            if (info.Kind == EntryKind.Missing) return;
            if (info.Kind != EntryKind.Directory)
            {
                TryDeleteFile(name);
                return;
            }
            if (depth > MaximumTreeDepth) throw new IOException("Directory tree exceeds the supported depth.");
            using (var child = OpenExistingDirectory(name))
            {
                // Listing a directory requires read on it, and unlinking an entry write+execute on its
                // directory, not on the entry, so an unreadable directory (0000, 0311) hides its children
                // and a read-only one (0555, 0500) refuses to lose them. Grant ourselves both on the pinned
                // directory before deleting its contents. The fd is already pinned to this real directory
                // (opened O_NOFOLLOW), so this never follows a symlink.
                var names = child.OwnedEntryNames();
                if (names.Length > 0) child.EnsureOwnerTraversable();
                foreach (var entry in names)
                    child.DeleteTree(entry, depth + 1);
            }
            if (UnlinkAt(_handle, name, AtRemoveDirectory) == 0) return;
            var error = Marshal.GetLastPInvokeError();
            if (error != ErrorNotFound) throw NativeIOException("Could not delete workspace directory", error);
        }

        internal bool DeleteOwnTree(string name, int depth = 0)
        {
            var info = Inspect(name);
            if (info.Kind == EntryKind.Missing) return true;
            if (info.Kind != EntryKind.Directory)
            {
                DeleteTree(name, depth);
                return true;
            }
            if (depth > MaximumTreeDepth) throw new IOException("Directory tree exceeds the supported depth.");
            using (var child = OpenExistingDirectory(name))
            {
                // Only a directory's owner can change its mode, so this is also the test of whose it is.
                if (Chmod(DescriptorPath(child._handle), 0x1c0) == 0)
                {
                    DeleteTree(name, depth);
                    return true;
                }
                if (Marshal.GetLastPInvokeError() != ErrorNotPermitted) throw NativeIOException("Could not make workspace directory writable for deletion", Marshal.GetLastPInvokeError());
                string[] names;
                // A share's unmounted mount point is root's, mode 0000: nothing in it, and nothing this user could list.
                try { names = child.EnumerateEntryNames().ToArray(); }
                catch (UnauthorizedAccessException) { return false; }
                foreach (var entry in names) child.DeleteOwnTree(entry, depth + 1);
                return false;
            }
        }

        // Every entry of a directory of this user's, one its owner closed to reading (a test's leftovers) included.
        private string[] OwnedEntryNames()
        {
            try { return EnumerateEntryNames().ToArray(); }
            catch (UnauthorizedAccessException)
            {
                EnsureOwnerTraversable();
                return EnumerateEntryNames().ToArray();
            }
        }

        // Gives this pinned directory mode 0700 (via its /proc/self/fd entry, so the pinned inode is changed, never a
        // path that could be swapped for a symlink): enough to list and traverse it and to unlink its entries.
        private void EnsureOwnerTraversable()
        {
            if (Chmod(DescriptorPath(_handle), 0x1c0) != 0)
                throw NativeIOException("Could not open a closed workspace directory");
        }

        // Allocated bytes beneath an entry (itself included), without following links.
        internal TreeUsage Measure(string name, long maximumEntries)
        {
            long bytes = 0, entries = 0;
            var truncated = false;
            void Walk(DirectoryHandle directory, string entry, int depth)
            {
                if (truncated) return;
                if (++entries > maximumEntries) { truncated = true; return; }
                var info = directory.Inspect(entry);
                bytes += info.AllocatedBytes;
                if (info.Kind != EntryKind.Directory || depth > MaximumTreeDepth) return;
                using var child = directory.OpenExistingDirectory(entry);
                foreach (var nested in child.EnumerateEntryNames().ToArray()) Walk(child, nested, depth + 1);
            }
            Walk(this, name, 0);
            return new(bytes, Math.Min(entries, maximumEntries), truncated);
        }

        // Severs any hard link shared with a file outside this subtree, by copying each
        // regular file whose link count is above one to a fresh inode and renaming it back.
        // Plan mode makes a few runtime directories writable inside an otherwise read-only
        // worktree; a link planted there in Build mode would otherwise let a plan-mode write
        // reach a tracked worktree or git file (Landlock authorizes by path, not inode). The
        // switch to plan already cancels the conversation's Build processes, so no writer races
        // this. Links wholly inside the writable subtree are harmless but are still broken; the
        // walk is bounded and a file too large to copy safely fails plan preparation closed.
        internal void BreakSharedHardLinks(string name, long maximumEntries, long maximumFileBytes, int depth = 0)
        {
            if (--maximumEntries < 0) throw new IOException("Plan-writable tree exceeds the supported entry count.");
            var info = Inspect(name);
            if (info.Kind == EntryKind.Directory)
            {
                if (depth > MaximumTreeDepth) throw new IOException("Plan-writable tree exceeds the supported depth.");
                using var child = OpenExistingDirectory(name);
                // A directory closed to its owner is opened and walked too: a plan-mode command, which runs as that
                // owner, could open it and reach a link inside.
                if (!info.Executable) child.EnsureOwnerTraversable();
                foreach (var nested in child.OwnedEntryNames())
                    child.BreakSharedHardLinks(nested, maximumEntries, maximumFileBytes, depth + 1);
                return;
            }
            if (info.Kind != EntryKind.RegularFile || info.LinkCount <= 1) return;
            if (info.Size > maximumFileBytes)
                throw new IOException(
                    $"A plan-writable file is a hard link larger than {maximumFileBytes} bytes and cannot be made private; no command was run.");
            var temporaryName = $".harness-unlink-{Guid.NewGuid():N}";
            try
            {
                using (var source = OpenFileForRead(name))
                using (var copy = CreateNewFile(temporaryName))
                {
                    source.CopyTo(copy);
                    // Installed tools are often hard links (rustup's proxies, cargo's outputs) and must stay executable.
                    PreserveMode(source, copy);
                }
                Replace(temporaryName, name);
            }
            catch
            {
                TryDeleteFile(temporaryName);
                throw;
            }
        }

        internal string? ReadSymbolicLink(string name)
        {
            ValidateEntryName(name);
            // Reuse the existing BCL decoding/size policy. Only the private
            // kernel fd path is followed; no agent-controlled ancestor reopens.
            return new FileInfo(Path.Combine(DescriptorPath(_handle), name)).LinkTarget;
        }

        internal void ReplaceSymbolicLink(string name, string relativeTarget)
        {
            ValidateEntryName(name);
            var temporaryName = $".harness-link-{Guid.NewGuid():N}";
            var created = false;
            try
            {
                if (SymlinkAt(relativeTarget, _handle, temporaryName) != 0)
                    throw NativeIOException("Could not create workspace symbolic link");
                created = true;
                Replace(temporaryName, name);
            }
            catch (Exception failure)
            {
                if (created) CleanupTemporaryFile(this, temporaryName, failure);
                throw;
            }
            // A successful rename consumed the owned staging name. Never unlink
            // a new entry that another writer may subsequently create there.
        }

        // Seeds a file in the root of workspace, which this handle must be, unless the name exists. Prepared in the
        // workspace's publication staging, so no workspace writer can substitute other bytes before the publication.
        internal void EnsureNewFile(string name, ReadOnlySpan<byte> content, string workspace)
        {
            ValidateEntryName(name);
            if (EntryExists(name, preventMountTraversal: false)) return;
            WorkspaceFileSystem.EnsureNewFile(this, name, content, workspace);
        }

        internal FileStream OpenFileForRead() =>
            OpenFile(FileName, flags: ONonBlock | OCloexec, FileAccess.Read);

        // Uses the already owned directory descriptor, including when its path
        // has been renamed. Resolution still rejects symlinks/nonregular files.
        internal FileStream OpenFileForRead(string name) =>
            OpenFile(name, flags: ONonBlock | OCloexec, FileAccess.Read);

        // The confined log append of device jobs: opens or creates, positioned at the end to resume. Nonblocking, because
        // opening a FIFO a command put at the log's path would otherwise wait for a reader forever; it is refused instead.
        internal FileStream OpenOrAppendFile(string name, int bufferSize = 8192)
        {
            var stream = OpenFile(name, OWriteOnly | OCreate | ONonBlock | OCloexec, FileAccess.Write, mode: Convert.ToUInt32("666", 8), bufferSize);
            stream.Seek(0, SeekOrigin.End);
            return stream;
        }

        internal FileStream CreateNewFile(
            string name,
            int bufferSize = 4096) => OpenFile(
                name, OWriteOnly | OCreate | OExclusive | OCloexec, FileAccess.Write,
                mode: Convert.ToUInt32("666", 8), bufferSize);

        internal bool TargetExists()
        {
            try
            {
                using var stream = OpenFileForRead();
                return true;
            }
            catch (WorkspaceIOException exception) when (exception.NativeErrorCode == ErrorNotFound)
            {
                return false;
            }
        }

        // Existence only, including nonregular/symlink leaf artifacts. Used by
        // service-private retirement capture; reading still requires a regular
        // file. FileName is one validated leaf, so ELOOP cannot name an ancestor.
        internal bool EntryExists() => EntryExists(FileName);

        private bool EntryExists(string name, bool preventMountTraversal = true)
        {
            try
            {
                using var entry = OpenAt2Handle(_handle, name, OPath | ONoFollow | OCloexec, 0,
                    preventMountTraversal);
                return true;
            }
            catch (WorkspaceIOException exception) when (exception.NativeErrorCode == ErrorNotFound) { return false; }
            catch (WorkspaceIOException exception) when (exception.NativeErrorCode == ErrorSymlinkLoop) { return true; }
        }

        internal bool IsCurrentParent(string workspace, string relativePath)
        {
            try
            {
                using var current = OpenParent(workspace, relativePath, createParents: false);
                return string.Equals(KernelPath(_handle), KernelPath(current._handle),
                    StringComparison.Ordinal);
            }
            catch (IOException)
            {
                return false;
            }
        }

        // Atomically publishes a file prepared in the publication staging directory as this
        // handle's FileName (or another entry of this directory): replacement (overwrite) or
        // create-only (CreateOnlyRename).
        internal void PublishFrom(DirectoryHandle staging, string stagingName, bool overwrite) =>
            PublishFrom(staging, stagingName, FileName, overwrite);

        internal void PublishFrom(DirectoryHandle staging, string stagingName, string destinationName, bool overwrite)
        {
            var error = overwrite ? Rename(staging._handle, stagingName, _handle, destinationName, 0)
                : CreateOnlyRename(staging._handle, stagingName, _handle, destinationName);
            if (error == 0) return;
            if (error == ErrorCrossDevice) throw new WorkspaceIOException(CrossMountPublicationMessage, error);
            throw NativeIOException("Could not atomically publish workspace file", error);
        }

        // Files a crashed process left behind. Only this service creates entries here, a live
        // publication finishes in far less than the age bound, and the removal count is bounded
        // per open so a large backlog is drained over several publications.
        internal void RemoveAbandonedStagingFiles()
        {
            var cutoff = (DateTimeOffset.UtcNow - AbandonedStagingAge).ToUnixTimeSeconds();
            var removed = 0;
            foreach (var name in EnumerateEntryNames().ToArray())
            {
                if (removed == MaximumAbandonedStagingRemovals) return;
                if (!IsStagingName(name)) continue;
                if (Statx(_handle, name, AtSymlinkNoFollow, StatxType | StatxModificationTime, out var metadata) != 0)
                {
                    var error = Marshal.GetLastPInvokeError();
                    if (error == ErrorNotFound) continue;
                    throw NativeIOException("Could not inspect an abandoned publication staging file", error);
                }
                if ((metadata.Mask & (StatxType | StatxModificationTime)) != (StatxType | StatxModificationTime)
                    || (metadata.Mode & FileTypeMask) != RegularFileType
                    || metadata.ModificationSeconds > cutoff)
                    continue;
                if (TryDeleteFile(name)) removed++;
            }
        }

        private static bool IsStagingName(string name) =>
            name.Length == 36 && name.EndsWith(".tmp", StringComparison.Ordinal)
            && name.AsSpan(0, 32).IndexOfAnyExcept("0123456789abcdef") < 0;

        // Atomically replaces an entry from a temporary name in this same directory. Whoever could substitute the
        // temporary could rename the same thing onto the destination directly, so this is only for entries whose
        // content nothing reports or relies on beyond that: tool links, link breaking in plan-writable directories,
        // and the repository exclude, which no sandbox reaches. A file whose bytes a result reports, or that must
        // never replace another writer's file, is prepared in the publication staging and published with PublishFrom.
        internal void Replace(string temporaryName, string destinationName)
        {
            var error = Rename(_handle, temporaryName, _handle, destinationName, 0);
            if (error != 0) throw NativeIOException("Could not atomically publish workspace file", error);
        }

        // Atomic ownership capture into this copy's retirement quarantine. No overwrite, symlink following or EXDEV
        // fallback (the caller picks a destination on the source's mount); a new original name after this move is
        // never ours to delete. Where the filesystem refuses RENAME_NOREPLACE (EINVAL: a Linux NFS client accepts no
        // rename flags) it is a plain rename after the destination is observed absent. That observation holds until
        // the rename: no sandbox policy grants a quarantine directory (the managed root's is service-private, a
        // share's is a sibling of the worktrees, like the publication staging), and its entry is created only by this
        // move, which only the owner of the copy's capture intent makes, once, under the journal row lock
        // (ManagedAttachmentRetirements.CleanupCoreAsync; an intent is released for another attempt only when its move
        // provably did not happen, ManagedAttachmentRetirements.Capture). A hard link would not do: the original may be any entry,
        // a directory included, and unlinking its agent-writable name after a link could remove a replacement.
        internal bool TryMoveTo(DirectoryHandle destination, string failure = "Could not capture managed attachment for retirement")
        {
            var error = Rename(_handle, FileName, destination._handle, destination.FileName, RenameNoReplace);
            if (error == ErrorInvalidArgument)
                error = destination.EntryExists() ? ErrorAlreadyExists
                    : Rename(_handle, FileName, destination._handle, destination.FileName, 0);
            if (error == 0) return true;
            if (error == ErrorNotFound) return false;
            throw NativeIOException(failure, error);
        }

        internal bool TryDeleteFile(string name)
        {
            if (UnlinkAt(_handle, name, flags: 0) == 0) return true;
            var error = Marshal.GetLastPInvokeError();
            if (error == ErrorNotFound) return false;
            throw NativeIOException("Could not delete workspace file", error);
        }

        internal bool TryDeleteEmptyDirectory(string name)
        {
            if (UnlinkAt(_handle, name, AtRemoveDirectory) == 0) return true;
            var error = Marshal.GetLastPInvokeError();
            if (error is ErrorNotFound or ErrorAlreadyExists or ErrorDirectoryNotEmpty) return false;
            throw NativeIOException("Could not delete workspace directory", error);
        }

        internal static void PreserveMode(FileStream source, FileStream destination)
        {
            if (!OperatingSystem.IsLinux()) return;
            var sourcePath = DescriptorPath(source.SafeFileHandle);
            var destinationPath = DescriptorPath(destination.SafeFileHandle);
            File.SetUnixFileMode(destinationPath, File.GetUnixFileMode(sourcePath));
        }

        private FileStream OpenFile(
            string name,
            int flags,
            FileAccess access,
            uint mode = 0,
            int bufferSize = 4096)
        {
            var fileHandle = OpenAt2Handle(_handle, name, flags, mode);
            try
            {
                // Opening a directory/FIFO read-only can succeed on Linux.
                // Validate the pinned descriptor, not a second path lookup.
                // statx predates the required openat2 kernel contract.
                if (Statx(fileHandle, "", AtEmptyPath, StatxType, out var metadata) != 0)
                    throw NativeIOException("Could not inspect confined workspace file type");
                if ((metadata.Mask & StatxType) == 0 || (metadata.Mode & FileTypeMask) != RegularFileType)
                    throw new IOException("Confined workspace file must be a regular file.");
                return new FileStream(fileHandle, access, bufferSize, isAsync: false);
            }
            catch
            {
                fileHandle.Dispose();
                throw;
            }
        }

        public void Dispose() => _handle.Dispose();
    }

    private const int MaximumTreeDepth = 256;

    internal sealed class CreatedFile(DirectoryHandle parent) : IDisposable
    {
        private DirectoryHandle? _parent = parent;
        private bool _committed;

        internal void Commit() => _committed = true;

        internal void Rollback(Exception? operationFailure = null)
        {
            var parentHandle = _parent;
            if (parentHandle is null || _committed) return;
            // This exact owned GUID copy is now either removed or explicitly
            // reported retained. Disposal must not retry and mask that result.
            _committed = true;
            CleanupTemporaryFile(parentHandle, parentHandle.FileName, operationFailure);
        }

        public void Dispose()
        {
            var parentHandle = Interlocked.Exchange(ref _parent, null);
            if (parentHandle is null) return;
            try
            {
                if (!_committed) CleanupTemporaryFile(parentHandle, parentHandle.FileName);
            }
            finally
            {
                parentHandle.Dispose();
            }
        }
    }

    private static SafeFileHandle OpenWorkspace(string workspace)
    {
        var fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspace));
        var parentPath = Path.GetDirectoryName(fullPath)
                         ?? throw new IOException("Workspace path has no parent directory.");
        var workspaceName = Path.GetFileName(fullPath);
        using var parent = OpenHandle(parentPath, OPath | ODirectory | OCloexec);
        return OpenAt2Handle(
            parent, workspaceName, OPath | ODirectory | ONoFollow | OCloexec,
            mode: 0, preventMountTraversal: false);
    }

    private static SafeFileHandle OpenHandle(string path, int flags)
    {
        var descriptor = Open(path, flags);
        if (descriptor < 0) throw NativeIOException("Could not open workspace path");
        return new SafeFileHandle((IntPtr)descriptor, ownsHandle: true);
    }

    private static SafeFileHandle OpenAt2Handle(
        SafeFileHandle directory,
        string path,
        int flags,
        uint mode,
        bool preventMountTraversal = true)
    {
        var how = new OpenHow
        {
            Flags = (ulong)flags,
            Mode = mode,
            Resolve = ResolveNoMagicLinks | ResolveNoSymbolicLinks | ResolveBeneath
                      | (preventMountTraversal ? ResolveNoCrossDevice : 0)
        };
        var descriptor = OpenAt2(
            OpenAt2SystemCall,
            directory,
            NativeName(path),
            ref how,
            (nuint)Marshal.SizeOf<OpenHow>());
        if (descriptor < 0)
            throw NativeIOException("Could not safely open workspace path");
        return new SafeFileHandle((IntPtr)descriptor, ownsHandle: true);
    }

    private static string NormalizeRelativePath(
        string relativePath,
        string workspace,
        bool allowWorkspaceRoot)
    {
        if (string.IsNullOrWhiteSpace(relativePath) || !TextBounds.IsPersistable(relativePath)
            || Path.IsPathFullyQualified(relativePath))
            throw new IOException("Workspace path must be nonempty and relative.");
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspace));
        var candidate = Path.GetFullPath(Path.Combine(root, relativePath));
        var prefix = root + Path.DirectorySeparatorChar;
        if (!candidate.StartsWith(prefix, StringComparison.Ordinal)
            && (!allowWorkspaceRoot || !string.Equals(candidate, root, StringComparison.Ordinal)))
            throw new IOException("Workspace path escaped its configured root.");
        return Path.GetRelativePath(root, candidate);
    }

    private static string KernelPath(SafeFileHandle handle) =>
        new FileInfo(DescriptorPath(handle)).LinkTarget ?? string.Empty;

    private static string DescriptorPath(SafeFileHandle handle) =>
        $"/proc/self/fd/{Descriptor(handle)}";

    private static int Descriptor(SafeFileHandle handle) => handle.DangerousGetHandle().ToInt32();

    private static void RequireLinux()
    {
        if (!OperatingSystem.IsLinux())
            throw new PlatformNotSupportedException(
                "Workspace file access requires Linux openat2 path confinement.");
    }

    /// <summary>A test's stand-in for renameat2: given its flags and the real call, the errno to report (0 for success).</summary>
    internal delegate int RenameInterceptor(uint flags, Func<int> rename);

    // Tests stand in for another filesystem on a local one: within this async flow every renameat2 goes through the
    // interceptor, which may make the real call, not make it, or do something else first. No setter outside tests.
    internal static readonly AsyncLocal<RenameInterceptor?> RenameForTesting = new();

    // A filesystem without rename flags: a renameat2 with flags fails with EINVAL, as it does on a Linux NFS client
    // (nfs_rename accepts no flags). Unlike the kernel, it fails before looking up either name.
    internal static readonly RenameInterceptor RefuseRenameFlags = (flags, rename) => flags != 0 ? ErrorInvalidArgument : rename();

    // renameat2; 0 or the errno.
    private static int Rename(SafeFileHandle fromDirectory, string fromName, SafeFileHandle toDirectory,
        string toName, uint flags)
    {
        if (RenameForTesting.Value is { } intercept)
            return intercept(flags, () => RenameAt2(fromDirectory, NativeName(fromName), toDirectory, NativeName(toName), flags) == 0 ? 0 : Marshal.GetLastPInvokeError());
        return RenameAt2(fromDirectory, NativeName(fromName), toDirectory, NativeName(toName), flags) == 0 ? 0 : Marshal.GetLastPInvokeError();
    }

    // Create-only publication of a file or symbolic link the service just wrote; 0 or the errno. RENAME_NOREPLACE, or
    // where the filesystem refuses the flag (EINVAL: a Linux NFS client accepts no rename flags) a hard link, which the
    // filesystem (for a share, the server) refuses with EEXIST when the name exists, then the unlink of the source
    // name. Either way an existing destination is never replaced, and a filesystem without hard links refuses the
    // publication rather than replacing. Until the unlink, the source name is a second link to the published file:
    // the source is always in the publication staging, where nothing else can reach it (and a crash there is swept
    // with the abandoned staging files).
    private static int CreateOnlyRename(SafeFileHandle fromDirectory, string fromName, SafeFileHandle toDirectory,
        string toName)
    {
        var error = Rename(fromDirectory, fromName, toDirectory, toName, RenameNoReplace);
        if (error != ErrorInvalidArgument) return error;
        if (LinkAt(fromDirectory, NativeName(fromName), toDirectory, NativeName(toName), 0) != 0) return Marshal.GetLastPInvokeError();
        if (UnlinkAt(fromDirectory, fromName, 0) == 0) return 0;
        error = Marshal.GetLastPInvokeError();
        if (error == ErrorNotFound) return 0; // The name we created is gone already; nothing of ours remains there.
        throw new WorkspaceIOException(
            $"The file was created at its destination, but its temporary name '{fromName}' (a second link to it) " +
            $"could not be removed: {new Win32Exception(error).Message} (errno {error}).", error);
    }

    private static WorkspaceIOException NativeIOException(string operation) =>
        NativeIOException(operation, Marshal.GetLastPInvokeError());

    private static WorkspaceIOException NativeIOException(string operation, int error) =>
        new($"{operation}: {new Win32Exception(error).Message} (errno {error}).", error);

    private sealed class WorkspaceIOException(string message, int nativeErrorCode)
        : IOException(message)
    {
        internal int NativeErrorCode { get; } = nativeErrorCode;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct OpenHow
    {
        internal ulong Flags;
        internal ulong Mode;
        internal ulong Resolve;
    }

    private static int Statx(SafeFileHandle descriptor, string path, int flags, uint mask, out FileTypeMetadata metadata) =>
        Statx(descriptor, NativeName(path), flags, mask, out metadata);

    private static int MkdirAt(SafeFileHandle directory, string name, uint mode) => MkdirAt(directory, NativeName(name), mode);

    private static int UnlinkAt(SafeFileHandle directory, string name, int flags) => UnlinkAt(directory, NativeName(name), flags);

    // Linux UAPI struct statx is 256 bytes. Only these explicitly requested
    // fields are observed; fixed offsets avoid libc's platform-specific stat.
    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct FileTypeMetadata
    {
        [FieldOffset(0)] internal uint Mask;
        [FieldOffset(16)] internal uint Nlink;
        [FieldOffset(20)] internal uint Uid;
        [FieldOffset(28)] internal ushort Mode;
        [FieldOffset(32)] internal ulong Inode;
        [FieldOffset(40)] internal ulong Size;
        [FieldOffset(48)] internal ulong Blocks;
        [FieldOffset(96)] internal long ChangeSeconds; // stx_ctime.tv_sec
        [FieldOffset(104)] internal uint ChangeNanoseconds;
        [FieldOffset(112)] internal long ModificationSeconds; // stx_mtime.tv_sec
        [FieldOffset(120)] internal uint ModificationNanoseconds;
        [FieldOffset(136)] internal uint DeviceMajor; // stx_dev_major (always reported)
        [FieldOffset(140)] internal uint DeviceMinor;
        [FieldOffset(144)] internal ulong MountId; // stx_mnt_id (STATX_MNT_ID, Linux 5.8)
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    [DllImport("libc", EntryPoint = "statx", SetLastError = true, CharSet = CharSet.Ansi,
        BestFitMapping = false, ThrowOnUnmappableChar = true)]
    private static extern int Statx(SafeFileHandle descriptor, byte[] path, int flags,
        uint mask, out FileTypeMetadata metadata);

    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    [DllImport("libc", EntryPoint = "geteuid")]
    private static extern uint GetEffectiveUserId();

    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    [DllImport("libc", EntryPoint = "open", SetLastError = true, CharSet = CharSet.Ansi,
        BestFitMapping = false, ThrowOnUnmappableChar = true)]
    private static extern int Open(string path, int flags);

    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    [DllImport("libc", EntryPoint = "opendir", SetLastError = true, CharSet = CharSet.Ansi,
        BestFitMapping = false, ThrowOnUnmappableChar = true)]
    private static extern nint OpenDirectoryStream(string path);

    // SetLastError clears errno first, so zero after a null result is the end of the directory.
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    [DllImport("libc", EntryPoint = "readdir", SetLastError = true)]
    private static extern nint ReadDirectoryStream(nint stream);

    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    [DllImport("libc", EntryPoint = "closedir", SetLastError = true)]
    private static extern int CloseDirectoryStream(nint stream);

    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    [DllImport("libc", EntryPoint = "syscall", SetLastError = true, CharSet = CharSet.Ansi,
        BestFitMapping = false, ThrowOnUnmappableChar = true)]
    private static extern int OpenAt2(
        long number,
        SafeFileHandle directoryFileDescriptor,
        byte[] path,
        ref OpenHow how,
        nuint size);

    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    [DllImport("libc", EntryPoint = "chmod", SetLastError = true, CharSet = CharSet.Ansi,
        BestFitMapping = false, ThrowOnUnmappableChar = true)]
    private static extern int Chmod(string path, uint mode);

    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    [DllImport("libc", EntryPoint = "mkdirat", SetLastError = true, CharSet = CharSet.Ansi,
        BestFitMapping = false, ThrowOnUnmappableChar = true)]
    private static extern int MkdirAt(
        SafeFileHandle directoryFileDescriptor,
        byte[] path,
        uint mode);

    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    [DllImport("libc", EntryPoint = "renameat2", SetLastError = true, CharSet = CharSet.Ansi,
        BestFitMapping = false, ThrowOnUnmappableChar = true)]
    private static extern int RenameAt2(
        SafeFileHandle oldDirectoryFileDescriptor,
        byte[] oldPath,
        SafeFileHandle newDirectoryFileDescriptor,
        byte[] newPath,
        uint flags);

    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    [DllImport("libc", EntryPoint = "linkat", SetLastError = true, CharSet = CharSet.Ansi,
        BestFitMapping = false, ThrowOnUnmappableChar = true)]
    private static extern int LinkAt(
        SafeFileHandle oldDirectoryFileDescriptor,
        byte[] oldPath,
        SafeFileHandle newDirectoryFileDescriptor,
        byte[] newPath,
        int flags);

    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    [DllImport("libc", EntryPoint = "symlinkat", SetLastError = true, CharSet = CharSet.Ansi,
        BestFitMapping = false, ThrowOnUnmappableChar = true)]
    private static extern int SymlinkAt(string target, SafeFileHandle directory, string path);

    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    [DllImport("libc", EntryPoint = "unlinkat", SetLastError = true, CharSet = CharSet.Ansi,
        BestFitMapping = false, ThrowOnUnmappableChar = true)]
    private static extern int UnlinkAt(
        SafeFileHandle directoryFileDescriptor,
        byte[] path,
        int flags);
}
