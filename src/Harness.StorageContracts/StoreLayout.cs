namespace Harness.Storage;

/// <summary>
/// The fixed names of the workspace store that the server and the storage-mount helper both walk:
/// <c>Workspaces:RootPath/.harness-backing</c> and <c>users/&lt;owner&gt;/projects/&lt;project&gt;</c>, where the helper mounts a
/// project's share (docs/remote-storage.md, "Workspace layout").
/// </summary>
public static class StoreLayout
{
    /// <summary>
    /// Written by deployment provisioning on the real backing filesystem. Its absence means the store is not mounted here, so
    /// nothing may be created or mounted: an empty tree on the wrong disk would look like an owner with no files.
    /// </summary>
    public const string BackingMarkerName = ".harness-backing";
    public const string UsersDirectory = "users";
    public const string ProjectsDirectory = "projects";
}
