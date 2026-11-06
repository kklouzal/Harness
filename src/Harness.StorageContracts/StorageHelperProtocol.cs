namespace Harness.Storage;

/// <summary>
/// Storage-mount helper control protocol (HTTP/1.1 + JSON over a Unix socket, bearer token).
/// Routes (all under <c>/v1</c>, owner and project IDs in canonical "D" form):
/// <list type="bullet">
/// <item><c>GET /v1/health</c> → <see cref="StorageHelperHealth"/>.</item>
/// <item><c>GET /v1/mounts</c> → <see cref="StorageMountList"/> (mount table only, no probes).</item>
/// <item><c>GET /v1/owners/{owner}/mounts/{id}?probe=true|false</c> → <see cref="StorageMountStatus"/>.</item>
/// <item><c>POST /v1/owners/{owner}/mounts/{id}</c> with <see cref="StorageMountRequest"/> → <see cref="StorageMountStatus"/>.</item>
/// <item><c>POST /v1/owners/{owner}/mounts/{id}/compatibility</c> → <see cref="GitCompatibilityReport"/>.</item>
/// <item><c>DELETE /v1/owners/{owner}/mounts/{id}?force=true|false&amp;removeMountPoint=true|false</c> → <see cref="StorageUnmountResult"/>.</item>
/// <item><c>POST /v1/owners/{owner}/retire</c> → <see cref="StorageOwnerRetirement"/>.</item>
/// </list>
/// Failures return <see cref="StorageHelperError"/> with a stable <see cref="StorageHelperError.Error"/> code.
/// </summary>
public static class StorageHelperProtocol
{
    public const int Version = 2;
    public const string DefaultSocketPath = "/run/harness-storage/helper.sock";
    public const string DefaultTokenPath = "/run/harness-storage/token";
    public const int MinimumTokenLength = 32;
    public const int MaximumRequestBytes = 16 * 1024;
    public const int MaximumResponseBytes = 64 * 1024;
    public const int MaximumDetailLength = 2048;

    public const string InvalidRequest = "invalid_request";
    public const string MountConflict = "mount_conflict";
    public const string MountFailed = "mount_failed";
    public const string NotMounted = "not_mounted";
    public const string OperationTimeout = "operation_timeout";
    public const string OperationBlocked = "operation_blocked";
    public const string UnmountFailed = "unmount_failed";
    public const string ProbeFailed = "probe_failed";
    /// <summary>The backing store is absent, or a directory on the way to the mount point lost its root ownership or mode 1770 (see the helper's WorkspaceLayout).</summary>
    public const string WorkspaceUnsafe = "workspace_unsafe";
}

public sealed record StorageHelperHealth(int ProtocolVersion, string Status);

public sealed record StorageMountRequest(RemoteStorageSettings Settings, SmbCredential? Credential)
{
    public override string ToString() => $"StorageMountRequest {{ Settings = {Settings}, Credential = {(Credential is null ? "none" : "[redacted]")} }}";
}

/// <summary>
/// One project's mount as the helper sees it. <see cref="Mounted"/> comes from the mount table,
/// which never blocks on the network; <see cref="Responsive"/> is a bounded <c>statfs</c> probe
/// in a killable child process (null when not probed or not mounted).
/// </summary>
public sealed record StorageMountStatus(
    Guid ProjectId,
    bool Mounted,
    string? FileSystemType,
    string? Source,
    bool? Responsive,
    long? ProbeMilliseconds,
    string? Detail);

public sealed record StorageOwnedMount(Guid OwnerId, StorageMountStatus Mount);

public sealed record StorageMountList(IReadOnlyList<StorageOwnedMount> Mounts);

/// <summary>
/// <see cref="Forced"/>: a normal unmount was busy or blocked (or force was requested), so the
/// helper used <c>MNT_FORCE|MNT_DETACH</c>, which aborts in-flight NFS requests with EIO and
/// detaches the mount; processes holding open files keep a detached reference until they close.
/// </summary>
public sealed record StorageUnmountResult(Guid ProjectId, bool WasMounted, bool Forced, bool MountPointRemoved, string? Detail);

/// <summary>An owner's root-owned directories are gone: what the workspace user cannot remove itself when an account is purged.</summary>
public sealed record StorageOwnerRetirement(Guid OwnerId, int MountPointsRemoved);

public sealed record StorageHelperError(string Error, string Message, string? Field = null);

/// <summary>
/// Git behaviour of a share, probed as the workspace user. <see cref="GitConfig"/> holds the
/// <c>core.symlinks</c>, <c>core.filemode</c> and <c>core.ignorecase</c> values the project's
/// repository must use; when <see cref="Supported"/> is false, <see cref="RefusalReason"/> says why
/// the share cannot hold a git project and the config is empty.
/// </summary>
public sealed record GitCompatibilityReport(
    bool Supported,
    string? RefusalReason,
    bool Symlinks,
    bool FileMode,
    bool CaseSensitive,
    bool HardLinks,
    bool ExclusiveCreate,
    bool AtomicRename,
    IReadOnlyDictionary<string, string> GitConfig,
    IReadOnlyList<string> Notes);
