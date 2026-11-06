using Harness.Storage;
using Microsoft.Win32.SafeHandles;

namespace Harness.StorageHelper;

/// <summary>
/// The path from the workspace root to every mount point must be one the workspace user (uid
/// 1654, the server and every owner's execution container) cannot change: mount helpers and umount
/// resolve the target by path, as root, in separate processes, so a directory that uid 1654 could
/// rename or replace by a symbolic link between the helper's check and the mount would let it mount a
/// share over any directory of the helper's root filesystem. The workspace root, <c>users</c>, each
/// owner's directory and that owner's <c>projects</c> are therefore root-owned, group workspace, mode
/// 1770: the workspace user still creates and removes its own entries (agent workspaces, local
/// projects), but the sticky bit stops it from renaming or removing entries root owns, and mount points
/// are always root-owned directories the helper created. Every change is made on an open descriptor,
/// never through a path.
///
/// The helper creates nothing above an owner's <c>projects</c>: <c>users</c> comes from deployment
/// provisioning and an owner's directory from the server, and the backing marker must exist, so an
/// unmounted store is refused instead of growing an empty tree on the wrong disk. Owners appear after the
/// helper starts, so every operation verifies this owner's chain rather than relying on a start-time pass.
/// </summary>
internal static class WorkspaceLayout
{
    internal const uint SharedDirectoryMode = 0x3f8; // 01770

    /// <summary>At helper start: takes ownership of the workspace root and, once provisioned, <c>users</c>.</summary>
    internal static void Secure(StorageHelperOptions options)
    {
        using var root = OpenRoot(options);
        Native.SetOwnerAndMode(root, options.GuardUserId, options.WorkspaceGroupId, SharedDirectoryMode);
        if (Native.TryGetMetadataAt(root, StoreLayout.UsersDirectory) is null) return;
        using var users = OpenChild(root, StoreLayout.UsersDirectory, "The workspace users directory");
        SecureOpened(options, root, users, StoreLayout.UsersDirectory, "The workspace users directory");
    }

    /// <summary>
    /// Opens this owner's <c>projects</c> after checking the chain above it: the backing marker is present, the
    /// workspace root and <c>users</c> still have the secured owner and mode, and the owner's directory exists.
    /// Anything else refuses the operation instead of mounting by an unprotected path.
    /// </summary>
    internal static SafeFileHandle OpenOwnerProjects(StorageHelperOptions options, Guid ownerId)
    {
        using var root = OpenRoot(options);
        if (Native.TryGetMetadataAt(root, StoreLayout.BackingMarkerName) is not { IsDirectory: false, IsSymbolicLink: false })
            throw new StorageOperationException(Harness.Storage.StorageHelperProtocol.WorkspaceUnsafe, 503,
                $"{options.WorkspaceRoot} has no {StoreLayout.BackingMarkerName} marker, so the workspace store is not mounted here; nothing was mounted or unmounted.");
        RequireSecured(options, Native.GetMetadata(root), options.WorkspaceRoot);
        using var users = OpenChild(root, StoreLayout.UsersDirectory, "The workspace users directory");
        RequireSecured(options, Native.GetMetadata(users), options.UsersDirectory);
        var ownerName = ownerId.ToString("D");
        using var owner = OpenChild(users, ownerName, "The owner's workspace directory");
        SecureOpened(options, users, owner, ownerName, "The owner's workspace directory");
        Native.TryMakeDirectoryAt(owner, StoreLayout.ProjectsDirectory, OwnerOnlyMode);
        var projects = OpenChild(owner, StoreLayout.ProjectsDirectory, "The owner's projects directory");
        try
        {
            SecureOpened(options, owner, projects, StoreLayout.ProjectsDirectory, "The owner's projects directory");
            return projects;
        }
        catch { projects.Dispose(); throw; }
    }

    // An owner's directory and projects start out belonging to the workspace user. A workspace-owned name
    // could still be swapped until it is root's, so the name must still resolve to the secured object.
    private static void SecureOpened(StorageHelperOptions options, SafeFileHandle parent, SafeFileHandle child, string name, string label)
    {
        var metadata = Native.GetMetadata(child);
        if (metadata.UserId == options.GuardUserId && metadata.GroupId == options.WorkspaceGroupId
            && metadata.Permissions == SharedDirectoryMode) return;
        Native.SetOwnerAndMode(child, options.GuardUserId, options.WorkspaceGroupId, SharedDirectoryMode);
        if (Native.TryGetMetadataAt(parent, name) is not { } named || !named.SameObject(Native.GetMetadata(child)))
            throw new StorageOperationException(Harness.Storage.StorageHelperProtocol.WorkspaceUnsafe, 503,
                $"{label} changed while it was being secured; nothing was mounted or unmounted.");
    }

    /// <summary>
    /// Prepares the mount point of this owner's <paramref name="projectId"/>: a root-owned empty directory with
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
            if (!IsEmptyDirectoryAt(projects, name))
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
        // server and execution containers (uid 1654) get EACCES there instead of silently writing local files.
        Native.SetOwnerAndMode(point, options.GuardUserId, options.GuardGroupId, (uint)options.GuardMode);
    }

    /// <summary>
    /// A purged account's root-owned skeleton (its directory, <c>projects</c> and any unmounted mount points), which the workspace
    /// user cannot remove and which only exist so it cannot rename them. Removal is rmdir alone, on descriptors: anything still
    /// holding content refuses, so this can never delete a file, and the caller has checked nothing is mounted. Safe to repeat.
    /// </summary>
    internal static int RemoveOwnerSkeleton(StorageHelperOptions options, Guid ownerId)
    {
        using var root = OpenRoot(options);
        if (Native.TryGetMetadataAt(root, StoreLayout.BackingMarkerName) is not { IsDirectory: false, IsSymbolicLink: false })
            throw new StorageOperationException(Harness.Storage.StorageHelperProtocol.WorkspaceUnsafe, 503,
                $"{options.WorkspaceRoot} has no {StoreLayout.BackingMarkerName} marker, so the workspace store is not mounted here; nothing was removed.");
        RequireSecured(options, Native.GetMetadata(root), options.WorkspaceRoot);
        using var users = OpenChild(root, StoreLayout.UsersDirectory, "The workspace users directory");
        RequireSecured(options, Native.GetMetadata(users), options.UsersDirectory);
        var ownerName = ownerId.ToString("D");
        if (Native.TryGetMetadataAt(users, ownerName) is null) return 0;
        using var owner = OpenChild(users, ownerName, "The owner's workspace directory");
        var removed = 0;
        try
        {
            if (Native.TryGetMetadataAt(owner, StoreLayout.ProjectsDirectory) is not null)
            {
                using var projects = OpenChild(owner, StoreLayout.ProjectsDirectory, "The owner's projects directory");
                foreach (var entry in Entries(projects))
                {
                    Native.RemoveDirectoryAt(projects, Path.GetFileName(entry));
                    removed++;
                }
                Native.RemoveDirectoryAt(owner, StoreLayout.ProjectsDirectory);
            }
            Native.RemoveDirectoryAt(users, ownerName);
        }
        catch (IOException failure)
        {
            throw new StorageOperationException(Harness.Storage.StorageHelperProtocol.MountConflict, 409,
                $"The owner's directory still holds content, so it was left in place: {failure.Message}");
        }
        return removed;
    }

    /// <summary>
    /// Whether <paramref name="name"/> in <paramref name="parent"/> is a directory with nothing in it, read through a no-follow descriptor:
    /// by path, a workspace-owned entry swapped for a link in between would have root report on somewhere else.
    /// </summary>
    internal static bool IsEmptyDirectoryAt(SafeFileHandle parent, string name)
    {
        using var directory = OpenChild(parent, name, "The project directory");
        return !Entries(directory).Any();
    }

    // Listed through the pinned descriptor, never by a path someone else could repoint.
    private static IEnumerable<string> Entries(SafeFileHandle directory) =>
        System.IO.Directory.EnumerateFileSystemEntries($"/proc/self/fd/{(int)directory.DangerousGetHandle()}");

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
