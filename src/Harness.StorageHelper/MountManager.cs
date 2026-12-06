using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;
using Harness.Storage;

namespace Harness.StorageHelper;

/// <summary>Executables, paths and bounds of the helper. Tests substitute executables and roots.</summary>
internal sealed record StorageHelperOptions(
    string WorkspaceRoot,
    string MountNfsExecutable = "/usr/sbin/mount.nfs",
    string MountCifsExecutable = "/usr/sbin/mount.cifs",
    string UmountExecutable = "/usr/bin/umount",
    string StatExecutable = "/usr/bin/stat",
    string SetprivExecutable = "/usr/bin/setpriv")
{
    internal TimeSpan MountTimeout { get; init; } = TimeSpan.FromSeconds(30);
    internal TimeSpan UnmountTimeout { get; init; } = TimeSpan.FromSeconds(10);
    internal TimeSpan ProbeTimeout { get; init; } = TimeSpan.FromSeconds(5);
    internal TimeSpan CompatibilityTimeout { get; init; } = TimeSpan.FromSeconds(30);

    // Owner and mode of an unmounted mount point (root, 0000); GuardUserId also owns the workspace
    // root and projects directory, with WorkspaceGroupId (WorkspaceLayout). Tests running
    // unprivileged use their own identity and an accessible mode; production never overrides them.
    internal int GuardUserId { get; init; }
    internal int GuardGroupId { get; init; }
    internal int WorkspaceGroupId { get; init; } = RemoteStorageValidation.WorkspaceGid;
    internal UnixFileMode GuardMode { get; init; } = UnixFileMode.None;

    /// <summary>Networks no share may be mounted from (<c>HARNESS_STORAGE_DENIED_NETWORKS</c>), beyond the fixed refusals.</summary>
    internal IReadOnlyList<IPNetwork> DeniedNetworks { get; init; } = RemoteStorageAddressPolicy.DefaultDeniedNetworks;
    /// <summary>
    /// Node addresses configured for refusal (<c>HARNESS_STORAGE_NODE_ADDRESSES</c>): other nodes
    /// this helper's own interfaces do not expose. This node's own addresses are added at each
    /// mount by <see cref="LocalAddresses"/> (the helper uses host networking).
    /// </summary>
    internal IReadOnlySet<IPAddress> ConfiguredNodeAddresses { get; init; } = new HashSet<IPAddress>();
    /// <summary>This host's interface addresses; the helper runs on the node's network, so they are the node's own. Tests substitute it.</summary>
    internal Func<IReadOnlySet<IPAddress>> LocalAddresses { get; init; } = RemoteStorageAddressPolicy.LocalAddresses;
    internal TimeSpan ResolveTimeout { get; init; } = TimeSpan.FromSeconds(5);
    /// <summary>Host name resolution (the node's resolver: the helper uses host networking). Tests substitute it.</summary>
    internal Func<string, CancellationToken, Task<IPAddress[]>> Resolve { get; init; } = Dns.GetHostAddressesAsync;

    internal string UsersDirectory => Path.Combine(WorkspaceRoot, StoreLayout.UsersDirectory);

    /// <summary>The only mount target: computed from the two UUIDs, never taken from a request as a path.</summary>
    internal string Target(Guid ownerId, Guid projectId) =>
        Path.Combine(UsersDirectory, ownerId.ToString("D"), StoreLayout.ProjectsDirectory, projectId.ToString("D"));
}

/// <summary>A helper operation failure with its protocol code and HTTP status.</summary>
internal sealed class StorageOperationException(string code, int status, string message) : Exception(message)
{
    internal string Code { get; } = code;
    internal int Status { get; } = status;
}

/// <summary>
/// Mount, unmount, status and compatibility for project shares. Mount state comes only from the
/// mount table; every operation that can touch a share runs in a bounded, killable child. One
/// operation per project at a time, and a project whose earlier child survived SIGKILL (blocked
/// in the kernel) is fenced until that child exits, so a stalled share cannot accumulate work.
/// </summary>
internal sealed class MountManager(
    StorageHelperOptions options,
    IChildProcessRunner runner,
    Func<IReadOnlyList<MountEntry>> readMountTable,
    CredentialFiles credentials,
    ILogger logger)
{
    private const int MaximumStackedUnmounts = 4;
    private readonly ConcurrentDictionary<(Guid Owner, Guid Project), SemaphoreSlim> _operations = new();
    private readonly ConcurrentDictionary<(Guid Owner, Guid Project), SemaphoreSlim> _probes = new();
    private readonly ConcurrentDictionary<(Guid Owner, Guid Project), Task> _blocked = new();
    private readonly ConcurrentDictionary<(Guid Owner, Guid Project), Task> _forceDetaching = new();

    internal StorageMountList List()
    {
        var mounts = new List<StorageOwnedMount>();
        var prefix = options.UsersDirectory + Path.DirectorySeparatorChar;
        foreach (var entry in readMountTable())
        {
            if (!entry.MountPoint.StartsWith(prefix, StringComparison.Ordinal)) continue;
            // users/<owner>/projects/<project>: exactly this shape, in canonical form.
            var parts = entry.MountPoint[prefix.Length..].Split(Path.DirectorySeparatorChar);
            if (parts.Length == 3 && parts[1] == StoreLayout.ProjectsDirectory
                && Guid.TryParseExact(parts[0], "D", out var owner) && owner.ToString("D") == parts[0]
                && Guid.TryParseExact(parts[2], "D", out var project) && project.ToString("D") == parts[2])
                mounts.Add(new(owner, new(project, true, entry.FileSystemType, entry.Source, null, null, null)));
        }
        return new(mounts);
    }

    internal async Task<StorageMountStatus> StatusAsync(Guid ownerId, Guid projectId, bool probe, CancellationToken cancellationToken)
    {
        var key = (ownerId, projectId);
        var mounted = MountTable.At(readMountTable(), options.Target(ownerId, projectId));
        if (mounted.Count == 0) return new(projectId, false, null, null, null, null, null);
        var top = mounted[^1];
        var stacked = mounted.Count > 1 ? $"{mounted.Count} mounts are stacked on the project directory; unmount to repair." : null;
        if (!probe) return new(projectId, true, top.FileSystemType, top.Source, null, null, stacked);
        if (Blocked(key) is { } blocked)
            return new(projectId, true, top.FileSystemType, top.Source, false, null, blocked);
        var gate = _probes.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        if (!await gate.WaitAsync(TimeSpan.Zero, cancellationToken))
            return new(projectId, true, top.FileSystemType, top.Source, null, null, "A previous probe of this share is still running.");
        try
        {
            var (responsive, milliseconds, detail) = await ProbeAsync(ownerId, projectId, cancellationToken);
            return new(projectId, true, top.FileSystemType, top.Source, responsive, milliseconds, stacked ?? detail);
        }
        finally { gate.Release(); }
    }

    internal async Task<StorageMountStatus> MountAsync(Guid ownerId, Guid projectId, StorageMountRequest request, CancellationToken cancellationToken)
    {
        var key = (ownerId, projectId);
        var nodeAddresses = NodeAddresses();
        var storage = RemoteStorageValidation.Validate(request.Settings, request.Credential, options.DeniedNetworks, nodeAddresses);
        var source = storage.SourceFor(await ResolveServerAsync(storage, nodeAddresses, cancellationToken));
        var target = options.Target(ownerId, projectId);
        var gate = _operations.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        var mountAttempted = false;
        try
        {
            RequireNotBlocked(key);
            var existing = MountTable.At(readMountTable(), target);
            if (existing.Count > 1)
                throw new StorageOperationException(StorageHelperProtocol.MountConflict, 409,
                    $"{existing.Count} mounts are stacked on the project directory; unmount it before mounting again.");
            if (existing.Count == 1)
            {
                // Mounted by this address (or, before addresses were pinned, by the configured name).
                if (existing[0].FileSystemType == storage.FileSystemType
                    && (existing[0].Source == source || existing[0].Source == storage.Source))
                    return await StatusAsync(ownerId, projectId, probe: true, cancellationToken);
                throw new StorageOperationException(StorageHelperProtocol.MountConflict, 409,
                    $"The project directory already holds {existing[0].FileSystemType} {existing[0].Source}; unmount it before changing the project's storage.");
            }
            using (var projects = WorkspaceLayout.OpenOwnerProjects(options, ownerId))
                WorkspaceLayout.PrepareMountPoint(options, projects, projectId);

            string? credentialFile = null;
            Exception? primary = null;
            Exception? cleanupFailure = null;
            ChildProcessResult result;
            try
            {
                var arguments = new List<string>();
                if (storage.Kind == RemoteStorageKind.Nfs)
                    arguments.AddRange([options.MountNfsExecutable, source, target, "-n", "-o", storage.OptionString]);
                else
                {
                    credentialFile = credentials.Write(storage.Credential!);
                    arguments.AddRange([options.MountCifsExecutable, source, target, "-n", "-o",
                        $"{storage.OptionString},credentials={credentialFile}"]);
                }
                cancellationToken.ThrowIfCancellationRequested();
                mountAttempted = true;
                result = await runner.RunAsync(new(arguments, options.MountTimeout), cancellationToken);
            }
            catch (Exception failure)
            {
                primary = failure;
                throw;
            }
            finally
            {
                if (credentialFile is not null)
                    try { CredentialFiles.Remove(credentialFile); }
                    catch (Exception cleanup) when (primary is not null)
                    { throw new AggregateException("The mount attempt and the credential file removal both failed.", primary, cleanup); }
                    catch (Exception cleanup) { cleanupFailure = cleanup; }
            }

            var mounted = MountTable.At(readMountTable(), target);
            FenceIfLingering(key, result);
            if (cleanupFailure is not null)
            {
                logger.LogError(cleanupFailure, "The credential file of project {ProjectId} could not be removed after its mount attempt", projectId);
                throw new StorageOperationException(StorageHelperProtocol.MountFailed, 500,
                    $"The SMB credential file could not be removed after the mount attempt, so the share was not kept mounted: {cleanupFailure.Message}");
            }
            if (!result.Succeeded)
            {
                logger.LogWarning("Mount of project {ProjectId} ({Source}) failed: exit {ExitCode}, timed out {TimedOut}",
                    projectId, source, result.ExitCode, result.TimedOut);
                throw result.TimedOut
                    ? new StorageOperationException(StorageHelperProtocol.OperationTimeout, 504,
                        $"Mounting {source} did not finish within {options.MountTimeout.TotalSeconds:0} s; the server may be unreachable. Nothing was mounted.")
                    : new StorageOperationException(StorageHelperProtocol.MountFailed, 502,
                        $"Mounting {source} failed: {Detail(result)}");
            }
            if (mounted.Count != 1 || mounted[0].FileSystemType != storage.FileSystemType)
                throw new StorageOperationException(StorageHelperProtocol.MountFailed, 502,
                    $"The mount helper reported success but the project directory does not hold exactly one {storage.FileSystemType} mount; it was detached.");
            var (responsive, milliseconds, detail) = await ProbeAsync(ownerId, projectId, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            logger.LogInformation("Mounted project {ProjectId}: {FileSystemType} {Source}", projectId, storage.FileSystemType, source);
            return new(projectId, true, mounted[0].FileSystemType, mounted[0].Source, responsive, milliseconds, detail);
        }
        catch (Exception failure) when (mountAttempted)
        {
            // The kernel may publish the mount before the child or initial probe can report
            // success. Reconcile a failed fresh attempt before releasing this project's gate.
            try
            {
                if (MountTable.At(readMountTable(), target).Count > 0)
                {
                    await DetachAsync(key, target, CancellationToken.None);
                    if (MountTable.At(readMountTable(), target).Count > 0)
                        throw new StorageOperationException(StorageHelperProtocol.UnmountFailed, 502,
                            "The failed mount could not be rolled back.");
                }
            }
            catch (Exception cleanup)
            {
                throw new AggregateException("The mount attempt and its rollback both failed.", failure, cleanup);
            }
            throw;
        }
        finally { gate.Release(); }
    }

    // The address to mount by: the literal itself, or the hostname resolved once with a deadline.
    // Every resolved address must pass the policy (one refused answer refuses the hostname), so a
    // name cannot mix a LAN address with a node or cluster one. NFS prefers IPv4; SMB needs IPv4
    // (as for literals). Mounting by the literal keeps DNS from changing it after the check.
    // This node's own addresses (host networking) plus any configured peer-node addresses, refused
    // so a share cannot reach a node. Without this node's addresses the share cannot be checked
    // against them, so the mount is refused (nothing is mounted; a later attempt reads them again).
    private IReadOnlySet<IPAddress> NodeAddresses()
    {
        IReadOnlySet<IPAddress> local;
        try { local = options.LocalAddresses(); }
        catch (NetworkInformationException exception)
        {
            logger.LogWarning(exception, "Could not read local interface addresses; the mount is refused");
            throw new StorageOperationException(StorageHelperProtocol.MountFailed, 502,
                "This node's network addresses could not be read, so the share's address cannot be checked against them. Nothing was mounted; try again.");
        }
        if (options.ConfiguredNodeAddresses.Count == 0) return local;
        var combined = new HashSet<IPAddress>(local);
        combined.UnionWith(options.ConfiguredNodeAddresses);
        return combined;
    }

    private async Task<IPAddress> ResolveServerAsync(ValidatedRemoteStorage storage, IReadOnlySet<IPAddress> nodeAddresses, CancellationToken cancellationToken)
    {
        if (storage.ServerAddress is { } literal) return literal;
        IPAddress[] addresses;
        using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            deadline.CancelAfter(options.ResolveTimeout);
            try { addresses = await options.Resolve(storage.Server, deadline.Token); }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new RemoteStorageValidationException("server",
                    $"The server name {storage.Server} did not resolve within {options.ResolveTimeout.TotalSeconds:0} s.");
            }
            catch (SocketException)
            {
                throw new RemoteStorageValidationException("server",
                    $"The server name {storage.Server} does not resolve.");
            }
        }
        addresses = addresses.Select(address => address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address).Distinct().ToArray();
        if (addresses.Length == 0)
            throw new RemoteStorageValidationException("server",
                $"The server name {storage.Server} resolves to no address.");
        foreach (var address in addresses)
            if (RemoteStorageAddressPolicy.Refusal(address, options.DeniedNetworks, nodeAddresses) is { } refused)
                throw new RemoteStorageValidationException("server",
                    $"The server name {storage.Server} resolves to {address}: {refused}");
        var chosen = addresses.FirstOrDefault(address => address.AddressFamily == AddressFamily.InterNetwork)
                     ?? (storage.Kind == RemoteStorageKind.Nfs ? addresses[0] : null);
        return chosen ?? throw new RemoteStorageValidationException("server",
            $"The SMB server name {storage.Server} has no IPv4 address; SMB shares are mounted over IPv4.");
    }

    /// <summary>The last step of an account purge: see <see cref="WorkspaceLayout.RemoveOwnerSkeleton"/>. Refuses while anything is mounted beneath the owner.</summary>
    internal StorageOwnerRetirement RetireOwner(Guid ownerId)
    {
        var prefix = Path.Combine(options.UsersDirectory, ownerId.ToString("D")) + Path.DirectorySeparatorChar;
        if (readMountTable().Any(entry => entry.MountPoint.StartsWith(prefix, StringComparison.Ordinal)))
            throw new StorageOperationException(StorageHelperProtocol.MountConflict, 409, "A share is still mounted beneath this owner; nothing was removed.");
        return new(ownerId, WorkspaceLayout.RemoveOwnerSkeleton(options, ownerId));
    }

    internal async Task<StorageUnmountResult> UnmountAsync(Guid ownerId, Guid projectId, bool force, bool removeMountPoint, CancellationToken cancellationToken)
    {
        var key = (ownerId, projectId);
        var gate = _operations.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            var target = options.Target(ownerId, projectId);
            // umount resolves the target by path as root: only through a secured layout.
            using var projects = WorkspaceLayout.OpenOwnerProjects(options, ownerId);
            var wasMounted = MountTable.At(readMountTable(), target).Count > 0;
            var forced = false;
            for (var attempt = 0; MountTable.At(readMountTable(), target).Count > 0; attempt++)
            {
                if (attempt == MaximumStackedUnmounts)
                    throw new StorageOperationException(StorageHelperProtocol.UnmountFailed, 502,
                        "The project directory is still mounted after repeated unmounts.");
                if (!force && !forced && Blocked(key) is null)
                {
                    var normal = await runner.RunAsync(new([options.UmountExecutable, "-i", "-c", target], options.UnmountTimeout), cancellationToken);
                    FenceIfLingering(key, normal);
                    if (normal.Succeeded) continue;
                    logger.LogWarning("Unmount of project {ProjectId} did not complete normally ({Detail}); forcing", projectId, Detail(normal));
                }
                forced = true;
                await DetachAsync(key, target, cancellationToken);
            }

            var removed = false;
            string? detail = forced
                ? "The share was force-detached: in-flight requests were aborted and processes with open files keep a detached reference until they close them."
                : null;
            if (removeMountPoint && Native.TryGetMetadataAt(projects, projectId.ToString("D")) is { } metadata)
            {
                if (!metadata.IsDirectory || metadata.IsSymbolicLink)
                    throw new StorageOperationException(StorageHelperProtocol.UnmountFailed, 502,
                        "The project mount point is not a plain directory; it was left in place.");
                if (!WorkspaceLayout.IsEmptyDirectoryAt(projects, projectId.ToString("D")))
                    detail = (detail is null ? "" : detail + " ") + "The mount point contains local files and was left in place.";
                else
                {
                    Native.RemoveDirectoryAt(projects, projectId.ToString("D"));
                    removed = true;
                }
            }
            logger.LogInformation("Unmounted project {ProjectId}: was mounted {WasMounted}, forced {Forced}, mount point removed {Removed}",
                projectId, wasMounted, forced, removed);
            return new(projectId, wasMounted, forced, removed, detail);
        }
        finally { gate.Release(); }
    }

    internal async Task<GitCompatibilityReport> CompatibilityAsync(Guid ownerId, Guid projectId, CancellationToken cancellationToken)
    {
        var key = (ownerId, projectId);
        var gate = _operations.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            RequireNotBlocked(key);
            var target = options.Target(ownerId, projectId);
            if (MountTable.At(readMountTable(), target).Count != 1)
                throw new StorageOperationException(StorageHelperProtocol.NotMounted, 409, "The project share is not mounted.");
            var identity = RemoteStorageValidation.WorkspaceUid.ToString(CultureInfo.InvariantCulture);
            var group = RemoteStorageValidation.WorkspaceGid.ToString(CultureInfo.InvariantCulture);
            var host = Environment.ProcessPath ?? throw new InvalidOperationException("The .NET host path is unknown.");
            var assembly = typeof(MountManager).Assembly.Location;
            var result = await runner.RunAsync(new(
                [options.SetprivExecutable, $"--reuid={identity}", $"--regid={group}", $"--groups={group}",
                    "--inh-caps=-all", "--bounding-set=-all", "--no-new-privs", "--",
                    host, assembly, StorageHelperHost.CompatibilityProbeArgument, target],
                options.CompatibilityTimeout,
                // .NET emulates FileShare with flock(), which NFS turns into a LOCK RPC that a recently
                // restarted server holds for its lock grace period (measured 57 s); git takes no
                // such locks, so the probe must not either.
                new Dictionary<string, string>
                {
                    ["DOTNET_EnableDiagnostics"] = "0",
                    ["DOTNET_SYSTEM_IO_DISABLEFILELOCKING"] = "1",
                    ["HOME"] = "/nonexistent"
                }), cancellationToken);
            FenceIfLingering(key, result);
            if (!result.Succeeded)
                throw result.TimedOut
                    ? new StorageOperationException(StorageHelperProtocol.OperationTimeout, 504,
                        $"The git compatibility probe did not finish within {options.CompatibilityTimeout.TotalSeconds:0} s; the share may have stopped responding.")
                    : new StorageOperationException(StorageHelperProtocol.ProbeFailed, 502, $"The git compatibility probe failed: {Detail(result)}");
            try
            {
                return JsonSerializer.Deserialize<GitCompatibilityReport>(result.StandardOutput, StorageHelperHost.Json)
                       ?? throw new JsonException("empty report");
            }
            catch (JsonException failure)
            {
                throw new StorageOperationException(StorageHelperProtocol.ProbeFailed, 502,
                    $"The git compatibility probe returned an unreadable report: {failure.Message}");
            }
        }
        finally { gate.Release(); }
    }

    // statfs always asks the server (NFS FSSTAT, SMB QUERY_FS_INFO), unlike stat, which the
    // attribute cache can answer; it runs as a child so a stalled share blocks only the child.
    private async Task<(bool Responsive, long Milliseconds, string? Detail)> ProbeAsync(Guid ownerId, Guid projectId, CancellationToken cancellationToken)
    {
        var key = (ownerId, projectId);
        var result = await runner.RunAsync(new([options.StatExecutable, "--file-system", "--format=%t", "--", options.Target(ownerId, projectId)],
            options.ProbeTimeout), cancellationToken);
        FenceIfLingering(key, result);
        if (result.Succeeded) return (true, result.ElapsedMilliseconds, null);
        return (false, result.ElapsedMilliseconds, result.TimedOut
            ? $"The share did not answer a filesystem query within {options.ProbeTimeout.TotalSeconds:0} s."
            : $"The share failed a filesystem query: {Detail(result)}");
    }

    // MNT_FORCE aborts in-flight NFS requests (they fail with EIO) and MNT_DETACH removes the
    // mount from every namespace at once. The umount child can still block in superblock
    // teardown on a silent server; killing it does not undo the detach, so success is judged
    // from the mount table.
    private async Task DetachAsync((Guid Owner, Guid Project) key, string target, CancellationToken cancellationToken)
    {
        // A force detach can release the mount or probe that was blocked first. Only one force
        // detach can be outstanding for this project under the operations gate.
        if (_forceDetaching.TryGetValue(key, out var pending))
        {
            if (!pending.IsCompleted)
                throw new StorageOperationException(StorageHelperProtocol.OperationBlocked, 503,
                    "A force detach of this share is still blocked in the kernel.");
            _forceDetaching.TryRemove(KeyValuePair.Create(key, pending));
        }
        var result = await runner.RunAsync(new([options.UmountExecutable, "-i", "-c", "-f", "-l", target], options.UnmountTimeout),
            cancellationToken);
        if (result.Lingering is { IsCompleted: false } lingering) _forceDetaching[key] = lingering;
        FenceIfLingering(key, result);
        var remaining = MountTable.At(readMountTable(), target).Count;
        if (!result.Succeeded && remaining > 0)
            throw new StorageOperationException(StorageHelperProtocol.UnmountFailed, 502,
                $"Force-detaching the project share failed: {Detail(result)}");
    }

    private string? Blocked((Guid Owner, Guid Project) key)
    {
        if (!_blocked.TryGetValue(key, out var lingering)) return null;
        if (!lingering.IsCompleted)
            return "An earlier operation on this share is still blocked in the kernel after SIGKILL; it will be released when the server answers or the mount is detached.";
        // Only this completed fence: a child fenced meanwhile stays fenced.
        _blocked.TryRemove(KeyValuePair.Create(key, lingering));
        return null;
    }

    private void RequireNotBlocked((Guid Owner, Guid Project) key)
    {
        if (Blocked(key) is { } message)
            throw new StorageOperationException(StorageHelperProtocol.OperationBlocked, 503, message);
    }

    private void FenceIfLingering((Guid Owner, Guid Project) key, ChildProcessResult result)
    {
        // A single forced detach may run beside an already blocked child. Keep the mount fenced until both exit.
        if (result.Lingering is { } lingering)
            _blocked.AddOrUpdate(key, lingering,
                (_, previous) => previous.IsCompleted ? lingering : Task.WhenAll(previous, lingering));
    }

    internal static string Detail(ChildProcessResult result)
    {
        var text = (result.StandardError.Trim().Length > 0 ? result.StandardError : result.StandardOutput).Trim();
        if (text.Length == 0) text = result.Exited ? $"exit status {result.ExitCode}" : "the process did not exit after SIGKILL";
        var printable = new string(text.Select(c => c is '\n' or '\t' || c >= ' ' && c != '\u007f' ? c : '?').ToArray());
        return printable.Length > StorageHelperProtocol.MaximumDetailLength
            ? printable[..StorageHelperProtocol.MaximumDetailLength]
            : printable;
    }
}
