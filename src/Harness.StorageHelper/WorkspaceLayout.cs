using Microsoft.Win32.SafeHandles;

namespace Harness.StorageHelper;

/// <summary>
/// The path from the workspace root to every mount point must be one the workspace user (uid
/// 1654, the server and the sidecar) cannot change: mount helpers and umount resolve the target by
/// path, as root, in separate processes, so a directory that uid 1654 could rename or replace by a
/// symbolic link between the helper's check and the mount would let it mount a share over any
/// directory of the helper's root filesystem. The workspace root and <c>projects</c> are therefore
/// root-owned, group workspace, mode 1770: the workspace user still creates and removes its own
/// entries (agent workspaces, local projects), but the sticky bit stops it from renaming or
/// removing entries root owns, and mount points are always root-owned directories the helper
/// created. Every change is made on an open descriptor, never through a path.
/// </summary>
internal static class WorkspaceLayout
{
    internal const uint SharedDirectoryMode = 0x3f8; // 01770

    /// <summary>At helper start: takes ownership of the workspace root and <c>projects</c>.</summary>
    internal static void Secure(StorageHelperOptions options)
    {
        using var root = OpenRoot(options);
        Native.SetOwnerAndMode(root, options.GuardUserId, options.WorkspaceGroupId, SharedDirectoryMode);
        Native.TryMakeDirectoryAt(root, ProjectsName, OwnerOnlyMode);
        using var projects = OpenChild(root, ProjectsName, "The workspace projects directory");
        Native.SetOwnerAndMode(projects, options.GuardUserId, options.WorkspaceGroupId, SharedDirectoryMode);
        // The name could have been swapped while it still belonged to the workspace user.
        if (Native.TryGetMetadataAt(root, ProjectsName) is not { } named || !named.SameObject(Native.GetMetadata(projects)))
            throw new InvalidOperationException("The workspace projects directory changed while it was being secured.");
    }

    /// <summary>
    /// Opens <c>projects</c> after checking that it and the workspace root still have the secured
    /// owner and mode; anything else (for example a server init step from an older manifest that
    /// handed them back to the workspace user) refuses the operation instead of mounting by an
    /// unprotected path.
    /// </summary>
    internal static SafeFileHandle OpenProjects(StorageHelperOptions options)
    {
        using var root = OpenRoot(options);
        RequireSecured(options, Native.GetMetadata(root), options.WorkspaceRoot);
        var projects = OpenChild(root, ProjectsName, "The workspace projects directory");
        try
        {
            RequireSecured(options, Native.GetMetadata(projects), options.ProjectsDirectory);
            return projects;
        }
        catch { projects.Dispose(); throw; }
    }

    /// <summary>
    /// Prepares the mount point of <paramref name="projectId"/>: a root-owned empty directory with
    /// the guard mode. An empty directory the helper did not prepare (for example one the workspace
    /// user created) is replaced, never adopted; local content is never hidden under a share.
    /// </summary>
    internal static void PrepareMountPoint(StorageHelperOptions options, SafeFileHandle projects, Guid projectId)
    {
        var name = projectId.ToString("D");
        if (Native.TryGetMetadataAt(projects, name) is { } existing)
        {
            if (!existing.IsDirectory)
                throw new StorageOperationException(Harness.Storage.StorageHelperProtocol.MountConflict, 409,
                    "The project path exists and is not a plain directory; refusing to mount over it.");
            if (System.IO.Directory.EnumerateFileSystemEntries(options.Target(projectId)).Any())
                throw new StorageOperationException(Harness.Storage.StorageHelperProtocol.MountConflict, 409,
                    "The project directory already has local content; refusing to hide it under a share.");
            if (existing.UserId != options.GuardUserId || existing.Permissions != (uint)options.GuardMode)
            {
                // rmdir refuses anything that is not an empty directory, whatever replaced it.
                Native.RemoveDirectoryAt(projects, name);
                CreateMountPoint(projects, name);
            }
        }
        else CreateMountPoint(projects, name);

        using var point = OpenChild(projects, name, "The project mount point");
        // Created (or adopted) by the helper; the sticky bit keeps the workspace user from replacing it.
        if (Native.GetMetadata(point).UserId != options.GuardUserId)
            throw new StorageOperationException(Harness.Storage.StorageHelperProtocol.MountConflict, 409,
                "The project mount point changed while it was being prepared; refusing to mount.");
        // The unmounted mount point is root-owned mode 0000: while the share is absent, the
        // server and sidecar (uid 1654) get EACCES there instead of silently writing local files.
        Native.SetOwnerAndMode(point, options.GuardUserId, options.GuardGroupId, (uint)options.GuardMode);
    }

    private const string ProjectsName = "projects";
    // Creation mode until the final owner and mode are set on the open directory.
    private const uint OwnerOnlyMode = 0x1c0; // 0700

    private static void CreateMountPoint(SafeFileHandle projects, string name)
    {
        if (!Native.TryMakeDirectoryAt(projects, name, OwnerOnlyMode))
            throw new StorageOperationException(Harness.Storage.StorageHelperProtocol.MountConflict, 409,
                "The project path appeared while the mount point was being prepared; refusing to mount over it.");
    }

    // In the helper container the workspace root is a volume mount point, which no rename can move.
    private static SafeFileHandle OpenRoot(StorageHelperOptions options)
    {
        try { return Native.OpenDirectory(null, options.WorkspaceRoot); }
        catch (IOException failure)
        {
            throw new InvalidOperationException($"Workspace root {options.WorkspaceRoot} must be an existing directory, not a link.", failure);
        }
    }

    private static SafeFileHandle OpenChild(SafeFileHandle parent, string name, string label)
    {
        try { return Native.OpenDirectory(parent, name); }
        catch (IOException failure)
        {
            throw new StorageOperationException(Harness.Storage.StorageHelperProtocol.WorkspaceUnsafe, 503,
                $"{label} is missing or is not a plain directory: {failure.Message}");
        }
    }

    private static void RequireSecured(StorageHelperOptions options, Native.Metadata metadata, string path)
    {
        if (metadata.UserId != options.GuardUserId || metadata.GroupId != options.WorkspaceGroupId
            || metadata.Permissions != SharedDirectoryMode)
            throw new StorageOperationException(Harness.Storage.StorageHelperProtocol.WorkspaceUnsafe, 503,
                $"{path} is not owned by root with group {options.WorkspaceGroupId} and mode 1770, so the workspace user " +
                "could redirect a mount; nothing was mounted or unmounted. Restart the storage helper to secure it again.");
    }
}
