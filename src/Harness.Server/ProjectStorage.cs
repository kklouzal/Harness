using System.Collections.Concurrent;
using Harness.Storage;

/// <summary>Remote project storage configuration (<c>ProjectStorage:*</c>, docs/remote-storage.md).</summary>
internal sealed record ProjectStorageSettings(
    string HelperSocketPath,
    string HelperTokenPath,
    TimeSpan ProbeInterval,
    TimeSpan StallAbortAfter)
{
    /// <summary>
    /// <c>ProjectStorage:DeniedNetworks</c>: CIDRs no share may use, checked here for IP literals so
    /// the form reports the field; the helper (same list, <c>HARNESS_STORAGE_DENIED_NETWORKS</c>) is
    /// authoritative and also checks resolved hostnames.
    /// </summary>
    internal IReadOnlyList<System.Net.IPNetwork> DeniedNetworks { get; init; } = RemoteStorageAddressPolicy.DefaultDeniedNetworks;

    /// <summary>
    /// <c>ProjectStorage:NodeAddresses</c>: cluster node IP addresses no share may use. The server
    /// runs in a Pod, so it cannot see the node's own addresses; it checks only this configured list
    /// for an early field error. The helper (host networking) additionally derives the node's own
    /// addresses from its interfaces and is authoritative.
    /// </summary>
    internal IReadOnlySet<System.Net.IPAddress> NodeAddresses { get; init; } = new HashSet<System.Net.IPAddress>();

    internal const int DefaultProbeIntervalSeconds = 10;
    internal const int DefaultStallAbortSeconds = 30;

    internal static ProjectStorageSettings FromConfiguration(IConfiguration configuration)
    {
        var socket = configuration["ProjectStorage:HelperSocketPath"] ?? StorageHelperProtocol.DefaultSocketPath;
        var token = configuration["ProjectStorage:HelperTokenPath"] ?? StorageHelperProtocol.DefaultTokenPath;
        if (!Path.IsPathFullyQualified(socket) || !Path.IsPathFullyQualified(token))
            throw new InvalidOperationException("ProjectStorage:HelperSocketPath and ProjectStorage:HelperTokenPath must be absolute paths.");
        return new(socket, token,
            TimeSpan.FromSeconds(Seconds(configuration, "ProjectStorage:ProbeIntervalSeconds", DefaultProbeIntervalSeconds, 2, 300)),
            TimeSpan.FromSeconds(Seconds(configuration, "ProjectStorage:StallAbortSeconds", DefaultStallAbortSeconds, 10, 600)))
        {
            DeniedNetworks = RemoteStorageAddressPolicy.ParseNetworks(configuration["ProjectStorage:DeniedNetworks"],
                "ProjectStorage:DeniedNetworks"),
            NodeAddresses = RemoteStorageAddressPolicy.ParseAddresses(configuration["ProjectStorage:NodeAddresses"],
                "ProjectStorage:NodeAddresses")
        };
    }

    private static int Seconds(IConfiguration configuration, string key, int fallback, int minimum, int maximum)
    {
        var text = configuration[key];
        if (text is null) return fallback;
        if (!int.TryParse(text, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var value)
            || value < minimum || value > maximum)
            throw new InvalidOperationException($"{key} must be an integer from {minimum} to {maximum}.");
        return value;
    }
}

/// <summary>
/// A project that lives on a remote share, as the projects store supplies it: its settings, or (when
/// the stored settings cannot be read) <see cref="SettingsError"/> instead, so one damaged row is that
/// project's problem only (it reports offline with the reason) and never fails a whole listing.
/// </summary>
internal sealed record RemoteProject(Guid OwnerUserId, Guid ProjectId, RemoteStorageSettings? Settings, string? SettingsError = null);

/// <summary>
/// Source of remote projects. Contract: <see cref="ListAsync"/> returns every ready project whose
/// <c>storage_kind</c> is <c>nfs</c> or <c>smb</c> with its current settings (the monitor keeps
/// them mounted); <see cref="FindAsync"/> returns one project of that owner with its remote settings in any
/// state, or null for a local, absent or another owner's project. A row whose settings cannot be read is returned with
/// <see cref="RemoteProject.SettingsError"/>; database failures propagate. The projects store implements it.
/// </summary>
internal interface IRemoteProjectSource
{
    Task<IReadOnlyList<RemoteProject>> ListAsync(CancellationToken cancellationToken);

    Task<RemoteProject?> FindAsync(Guid ownerUserId, Guid projectId, CancellationToken cancellationToken);
}

/// <summary>
/// The one gate for server-side access to a project's tree (runs, tools, git, maintenance,
/// upstream, file browsing). Returns at once for a local project; for a remote project throws
/// <see cref="ProjectStorageOfflineException"/> unless its share is mounted and answering. The caller names the
/// project's owner, which it already holds (an execution root, a project row or an owner-scoped claim).
/// </summary>
internal interface IProjectTreeGate
{
    Task RequireTreeAvailableAsync(Guid ownerUserId, Guid projectId, CancellationToken cancellationToken);
}

/// <summary>Availability of one remote project. <see cref="State"/> is <c>online</c>, <c>offline</c> or <c>unknown</c>.</summary>
internal sealed record ProjectStorageStatus(
    Guid ProjectId,
    string State,
    string? Reason,
    DateTimeOffset? CheckedAt,
    long? ProbeMilliseconds,
    string? Source)
{
    internal const string Online = "online";
    internal const string Offline = "offline";
    internal const string Unknown = "unknown";

    internal bool IsOnline => State == Online;
}

/// <summary>
/// The project's storage cannot be used. Callers refuse the run, rewind or pull-request action
/// with this message; there is never a fallback to local storage (that would split history).
/// </summary>
internal sealed class ProjectStorageOfflineException(Guid projectId, string reason)
    : InvalidOperationException($"Project storage is offline: {reason} Runs, rewinds and pull-request actions are refused until the share is reachable; Harness never falls back to local storage.")
{
    internal const string Code = "project_storage_offline";
    internal Guid ProjectId { get; } = projectId;
    internal string Reason { get; } = reason;
}

/// <summary>
/// Server-side owner of remote project storage (docs/remote-storage.md). The server never
/// touches a share to decide availability: mounts and probes happen in the privileged helper,
/// whose children absorb any stall. Status is cached per project and refreshed off the request
/// path by <see cref="ProjectStorageMonitor"/>; request paths read the cache and only ask the
/// helper (with a deadline) when the cached answer is stale. Nothing is mounted outside the owner's approved remote
/// roots (<see cref="RemoteRoots"/>), and the monitor unmounts a share whose root was withdrawn.
/// </summary>
internal sealed class ProjectStorage(
    IStorageHelper helper,
    ProjectStorageCredentialStore credentials,
    ProjectStorageSettings settings,
    IRemoteRootApprovals approvals,
    TimeProvider time,
    ILogger<ProjectStorage> logger,
    IRemoteProjectSource? source = null) : IProjectTreeGate
{
    private const int MonitorParallelism = 4;
    private static readonly TimeSpan MaximumMountBackoff = TimeSpan.FromMinutes(5);
    // A project whose mount point is being removed (deletion or failed setup) is not remounted by
    // the monitor for this long, which outlasts the unmount deadline plus the deleting
    // transaction's commit; after it a project that still exists (its deletion was refused or
    // rolled back) is mounted again.
    internal static readonly TimeSpan RetirementHold = TimeSpan.FromMinutes(2);
    private readonly ConcurrentDictionary<Guid, Entry> _entries = new();
    private readonly ConcurrentDictionary<Guid, DateTimeOffset> _retiring = new();
    // A project's owner and storage kind never change after creation, so whether it is remote is cached per owner and project.
    private readonly ConcurrentDictionary<(Guid Owner, Guid Project), bool> _remote = new();

    /// <summary>The configured address deny list, for field validation before a project is created.</summary>
    internal IReadOnlyList<System.Net.IPNetwork> DeniedNetworks => settings.DeniedNetworks;

    /// <summary>The configured cluster-node addresses, for field validation before a project is created.</summary>
    internal IReadOnlySet<System.Net.IPAddress> NodeAddresses => settings.NodeAddresses;

    /// <summary><see cref="IProjectTreeGate"/>: local projects pass; remote ones must be online.</summary>
    public async Task RequireTreeAvailableAsync(Guid ownerUserId, Guid projectId, CancellationToken cancellationToken)
    {
        if (await IsRemoteAsync(ownerUserId, projectId, cancellationToken)) await RequireAvailableAsync(ownerUserId, projectId, cancellationToken);
    }

    private async Task<bool> IsRemoteAsync(Guid ownerUserId, Guid projectId, CancellationToken cancellationToken)
    {
        if (_remote.TryGetValue((ownerUserId, projectId), out var remote)) return remote;
        remote = source is not null && await source.FindAsync(ownerUserId, projectId, cancellationToken) is not null;
        return _remote.GetOrAdd((ownerUserId, projectId), remote);
    }

    /// <summary>Forgets a deleted project (its cached kind and status).</summary>
    internal void Forget(Guid ownerUserId, Guid projectId)
    {
        _remote.TryRemove((ownerUserId, projectId), out _);
        _entries.TryRemove(projectId, out _);
    }

    private sealed class Entry(Guid projectId)
    {
        internal SemaphoreSlim Gate { get; } = new(1, 1);
        internal ProjectStorageStatus Status = new(projectId, ProjectStorageStatus.Unknown,
            "Not checked since the server started.", null, null, null);
        internal string? MountedIdentity;
        internal DateTimeOffset? UnresponsiveSince;
        internal DateTimeOffset NextMountAttempt = DateTimeOffset.MinValue;
        internal int MountFailures;
        // One helper probe per project at a time: concurrent requests share it instead of
        // colliding in the helper's per-project probe gate (which answers "still running").
        internal readonly Lock ProbeGate = new();
        internal Task<StorageMountStatus>? Probe;
    }

    /// <summary>Cached availability; never blocks and never contacts the helper.</summary>
    internal ProjectStorageStatus GetStatus(Guid projectId) =>
        _entries.TryGetValue(projectId, out var entry) ? Volatile.Read(ref entry.Status)
            : new(projectId, ProjectStorageStatus.Unknown, "Not checked since the server started.", null, null, null);

    /// <summary>
    /// Mounts the project's share if it is not mounted (idempotent), probes it and records the
    /// result. Call before creating or using a remote project's tree. Validation failures throw
    /// <see cref="RemoteStorageValidationException"/>; a location outside the owner's approved roots, an unreachable
    /// share or helper throws <see cref="ProjectStorageOfflineException"/> and leaves the project offline.
    /// </summary>
    internal async Task<ProjectStorageStatus> EnsureMountedAsync(Guid ownerUserId, Guid projectId, RemoteStorageSettings storage,
        CancellationToken cancellationToken)
    {
        var entry = Track(projectId);
        _remote[(ownerUserId, projectId)] = true;
        await entry.Gate.WaitAsync(cancellationToken);
        try
        {
            var approved = RemoteRoots.Covers(await approvals.RootsAsync(ownerUserId, cancellationToken), storage);
            var status = await MountCoreAsync(entry, ownerUserId, projectId, storage, approved, cancellationToken);
            return status.IsOnline ? status : throw new ProjectStorageOfflineException(projectId, status.Reason!);
        }
        finally { entry.Gate.Release(); }
    }

    /// <summary>
    /// The user's "Check now": one probe regardless of how fresh the cached state is and, when the share is not
    /// mounted, one mount attempt at once instead of at the end of the monitor's backoff (a failed attempt extends
    /// the backoff as usual and publishes the helper's reason). While the monitor or another request holds the
    /// project, or its mount point is being removed, the cached state is the answer.
    /// </summary>
    internal async Task<ProjectStorageStatus> CheckNowAsync(Guid ownerUserId, Guid projectId, RemoteStorageSettings storage,
        CancellationToken cancellationToken)
    {
        var entry = Track(projectId);
        _remote[(ownerUserId, projectId)] = true;
        if (!await entry.Gate.WaitAsync(TimeSpan.Zero, cancellationToken)) return Volatile.Read(ref entry.Status);
        try
        {
            if (_retiring.ContainsKey(projectId)) return Volatile.Read(ref entry.Status);
            var status = await ProbeAsync(entry, ownerUserId, projectId, cancellationToken);
            if (status.Mounted)
                // The stall clock and the forced detach stay with the monitor; this only reports what the probe saw.
                return status.Responsive switch
                {
                    true => Publish(entry, projectId, ProjectStorageStatus.Online, null, status.ProbeMilliseconds, status.Source),
                    null => Volatile.Read(ref entry.Status),
                    false => Publish(entry, projectId, ProjectStorageStatus.Offline,
                        status.Detail ?? "The share did not answer a probe.", status.ProbeMilliseconds, status.Source)
                };
            // Not mounted, whatever was recorded: without this a cached online state of the same identity would answer
            // for a share that was unmounted since, and nothing would be mounted.
            entry.MountedIdentity = null;
            var approved = RemoteRoots.Covers(await approvals.RootsAsync(ownerUserId, cancellationToken), storage);
            return await MountCoreAsync(entry, ownerUserId, projectId, storage, approved, cancellationToken);
        }
        catch (Exception failure) when (failure is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // As in a monitor pass: an unreadable credential, settings that no longer validate or a helper refusal
            // leave the project offline with the reason.
            logger.LogWarning(failure, "Checking remote storage of project {ProjectId} on request failed", projectId);
            return Publish(entry, projectId, ProjectStorageStatus.Offline, failure is StorageHelperException ? failure.Message
                : $"Harness could not check or mount the share: {TextBounds.BoundDiagnostic(failure.Message, 500)}", null, null);
        }
        finally { entry.Gate.Release(); }
    }

    /// <summary>
    /// Why the helper could not unmount this project's share now, or null: one status read without a share probe.
    /// Asked before a project's conversations are deleted for its deletion, whose last step is the unmount, so a
    /// helper that is down is known while nothing is deleted yet. A share that stalls is not a reason: the unmount
    /// force-detaches it.
    /// </summary>
    internal async Task<string?> UnmountBlockerAsync(Guid ownerUserId, Guid projectId, CancellationToken cancellationToken)
    {
        try
        {
            await helper.GetStatusAsync(ownerUserId, projectId, probe: false, cancellationToken);
            return null;
        }
        catch (StorageHelperException failure)
        {
            return $"The project's share cannot be unmounted right now, which deleting the project needs: {failure.Message} Try again when the storage helper answers.";
        }
    }

    /// <summary>True when the share is mounted and answered a probe recently; asks the helper only when stale.</summary>
    internal async Task<bool> IsAvailableAsync(Guid ownerUserId, Guid projectId, CancellationToken cancellationToken) =>
        (await CurrentAsync(ownerUserId, projectId, cancellationToken)).IsOnline;

    /// <summary>
    /// Refuses (<see cref="RemoteStorageValidationException"/>) a change to a project whose location is outside its
    /// owner's approved roots, such as a new SMB credential, before anything is stored or mounted.
    /// </summary>
    internal async Task RequireApprovedAsync(Guid ownerUserId, RemoteStorageSettings storage, CancellationToken cancellationToken)
    {
        if (!RemoteRoots.Covers(await approvals.RootsAsync(ownerUserId, cancellationToken), storage))
            throw new RemoteStorageValidationException("server", RemoteRoots.NotApprovedReason);
    }

    /// <summary>Gate for runs, rewinds and PR actions on a remote project.</summary>
    internal async Task RequireAvailableAsync(Guid ownerUserId, Guid projectId, CancellationToken cancellationToken)
    {
        var status = await CurrentAsync(ownerUserId, projectId, cancellationToken);
        if (!status.IsOnline) throw new ProjectStorageOfflineException(projectId, status.Reason ?? "Its state is unknown.");
    }

    /// <summary>Probes git behaviour on the mounted share (as uid 1654) for a new remote project.</summary>
    internal async Task<GitCompatibilityReport> CheckGitCompatibilityAsync(Guid ownerUserId, Guid projectId, CancellationToken cancellationToken)
    {
        await RequireAvailableAsync(ownerUserId, projectId, cancellationToken);
        try { return await helper.CheckGitCompatibilityAsync(ownerUserId, projectId, cancellationToken); }
        catch (StorageHelperException failure)
        {
            throw new ProjectStorageOfflineException(projectId, $"The git compatibility probe could not run: {failure.Message}");
        }
    }

    /// <summary>
    /// Unmounts the share (normal unmount, forced detach if busy or blocked) on project deletion
    /// or a storage change. With <paramref name="removeMountPoint"/> the empty mount point is removed
    /// and the project is forgotten; otherwise it stays offline until mounted again.
    /// </summary>
    internal async Task<StorageUnmountResult> UnmountAsync(Guid ownerUserId, Guid projectId, bool removeMountPoint, CancellationToken cancellationToken)
    {
        var entry = Track(projectId);
        await entry.Gate.WaitAsync(cancellationToken);
        if (removeMountPoint) _retiring[projectId] = time.GetUtcNow();
        try
        {
            StorageUnmountResult result;
            try { result = await helper.UnmountAsync(ownerUserId, projectId, force: false, removeMountPoint, cancellationToken); }
            catch when (removeMountPoint)
            {
                // The removal (and so the deletion) is refused; the project keeps being monitored.
                _retiring.TryRemove(projectId, out _);
                throw;
            }
            entry.MountedIdentity = null;
            entry.UnresponsiveSince = null;
            Publish(entry, projectId, ProjectStorageStatus.Offline, "The share was unmounted.", null, null);
            if (removeMountPoint && result.MountPointRemoved) Forget(ownerUserId, projectId);
            return result;
        }
        finally { entry.Gate.Release(); }
    }

    /// <summary>
    /// One monitor pass over every remote project: mount what is not mounted (with backoff),
    /// mark unresponsive shares offline, and force-detach a share that stayed silent for
    /// <see cref="ProjectStorageSettings.StallAbortAfter"/>, which fails its in-flight operations
    /// instead of leaving server and execution-container threads blocked.
    /// </summary>
    internal async Task MonitorAsync(IReadOnlyList<RemoteProject> projects, CancellationToken cancellationToken)
    {
        var listed = projects.Select(project => project.ProjectId).ToHashSet();
        foreach (var project in projects) _remote[(project.OwnerUserId, project.ProjectId)] = true;
        // One read per owner and pass: a withdrawn root takes effect at the next pass.
        var roots = new Dictionary<Guid, IReadOnlyList<RemoteStorageLocation>>();
        foreach (var owner in projects.Select(project => project.OwnerUserId).Distinct())
            roots[owner] = await approvals.RootsAsync(owner, cancellationToken);
        foreach (var (retired, since) in _retiring)
            if (!listed.Contains(retired) && time.GetUtcNow() - since > RetirementHold) _retiring.TryRemove(retired, out _);
        foreach (var tracked in _entries.Keys)
            if (!listed.Contains(tracked)) _entries.TryRemove(tracked, out _);
        await Parallel.ForEachAsync(projects, new ParallelOptions
        {
            MaxDegreeOfParallelism = MonitorParallelism,
            CancellationToken = cancellationToken
        }, async (project, token) =>
        {
            var entry = Track(project.ProjectId);
            // A request-path mount or unmount owns the project right now; check next pass.
            if (!await entry.Gate.WaitAsync(TimeSpan.Zero, token)) return;
            try { await MonitorOneAsync(entry, project, RemoteRoots.Covers(roots[project.OwnerUserId], project.Settings), token); }
            catch (Exception failure) when (failure is not OperationCanceledException || !token.IsCancellationRequested)
            {
                // One project's failure (unreadable credential, settings that no longer validate, a
                // helper refusal) must not end the pass: the other shares still need their probes
                // and stall detaches. It is offline with its reason and retried with backoff.
                entry.MountFailures++;
                entry.NextMountAttempt = time.GetUtcNow() + Backoff(entry.MountFailures);
                logger.LogWarning(failure, "Monitoring remote storage of project {ProjectId} failed", project.ProjectId);
                Publish(entry, project.ProjectId, ProjectStorageStatus.Offline,
                    $"Harness could not check or mount the share: {TextBounds.BoundDiagnostic(failure.Message, 500)}", null, null);
            }
            finally { entry.Gate.Release(); }
        });
    }

    private async Task MonitorOneAsync(Entry entry, RemoteProject project, bool approved, CancellationToken cancellationToken)
    {
        if (!approved)
        {
            await WithdrawAsync(entry, project, cancellationToken);
            return;
        }
        StorageMountStatus status;
        try { status = await ProbeAsync(entry, project.OwnerUserId, project.ProjectId, cancellationToken); }
        catch (StorageHelperException failure)
        {
            Publish(entry, project.ProjectId, ProjectStorageStatus.Offline, failure.Message, null, null);
            return;
        }
        if (!status.Mounted)
        {
            entry.MountedIdentity = null;
            if (await RetiringAsync(project.OwnerUserId, project.ProjectId, cancellationToken))
                Publish(entry, project.ProjectId, ProjectStorageStatus.Offline, "The project is being deleted.", null, null);
            else if (project.Settings is null)
                // Damaged stored settings: nothing to mount from, but a share mounted earlier is still
                // probed (and force-detached when it stalls) by the mounted branch below.
                Publish(entry, project.ProjectId, ProjectStorageStatus.Offline,
                    $"The project's stored storage settings could not be read ({project.SettingsError}). Storage settings cannot be edited: delete the project (its files stay on the share) and create it again.", null, null);
            else if (time.GetUtcNow() >= entry.NextMountAttempt)
                await MountCoreAsync(entry, project.OwnerUserId, project.ProjectId, project.Settings, approved: true, cancellationToken);
            else if (Volatile.Read(ref entry.Status).IsOnline)
                Publish(entry, project.ProjectId, ProjectStorageStatus.Offline, "The share is not mounted.", null, null);
            return;
        }
        if (status.Responsive == true)
        {
            entry.UnresponsiveSince = null;
            Publish(entry, project.ProjectId, ProjectStorageStatus.Online, null, status.ProbeMilliseconds, status.Source);
            return;
        }
        if (status.Responsive is null) return; // A previous probe is still running; nothing new is known.

        var now = time.GetUtcNow();
        entry.UnresponsiveSince ??= now;
        var silent = now - entry.UnresponsiveSince.Value;
        if (silent < settings.StallAbortAfter)
        {
            Publish(entry, project.ProjectId, ProjectStorageStatus.Offline,
                $"The share has not answered for {silent.TotalSeconds:0} s ({status.Detail}). Operations already waiting on it fail when it is detached after {settings.StallAbortAfter.TotalSeconds:0} s.",
                status.ProbeMilliseconds, status.Source);
            return;
        }
        string reason;
        try
        {
            await helper.UnmountAsync(project.OwnerUserId, project.ProjectId, force: true, removeMountPoint: false, cancellationToken);
            entry.MountedIdentity = null;
            entry.NextMountAttempt = now;
            reason = $"The share stopped answering for {silent.TotalSeconds:0} s, so Harness detached it and its in-flight file operations failed. It is remounted when the server answers again.";
            logger.LogWarning("Remote storage of project {ProjectId} ({Source}) was silent for {Seconds} s and was force-detached",
                project.ProjectId, status.Source, silent.TotalSeconds);
        }
        catch (StorageHelperException failure)
        {
            reason = $"The share stopped answering for {silent.TotalSeconds:0} s and could not be detached: {failure.Message}";
            logger.LogError("Force-detaching the silent share of project {ProjectId} failed: {Failure}", project.ProjectId, failure.Message);
        }
        entry.UnresponsiveSince = null;
        Publish(entry, project.ProjectId, ProjectStorageStatus.Offline, reason, null, status.Source);
    }

    // A project outside its owner's approved roots (unreadable settings cannot be judged, so they count as outside), or
    // whose root was withdrawn: never probed or mounted, and a mounted share is unmounted (a busy one force-detached),
    // which ends the owner's execution container's view of it too. The project stays offline until a root covers it.
    private async Task WithdrawAsync(Entry entry, RemoteProject project, CancellationToken cancellationToken)
    {
        entry.UnresponsiveSince = null;
        try
        {
            if ((await helper.GetStatusAsync(project.OwnerUserId, project.ProjectId, probe: false, cancellationToken)).Mounted)
            {
                await helper.UnmountAsync(project.OwnerUserId, project.ProjectId, force: false, removeMountPoint: false, cancellationToken);
                logger.LogWarning("Remote storage of project {ProjectId} is outside its owner's approved roots and was unmounted", project.ProjectId);
            }
            entry.MountedIdentity = null;
        }
        catch (StorageHelperException failure)
        {
            Publish(entry, project.ProjectId, ProjectStorageStatus.Offline,
                $"{RemoteRoots.NotApprovedReason} Unmounting the share failed and is retried: {failure.Message}", null, null);
            return;
        }
        Publish(entry, project.ProjectId, ProjectStorageStatus.Offline, project.Settings is null
            ? $"The project's stored storage settings could not be read ({project.SettingsError}). Storage settings cannot be edited: delete the project (its files stay on the share) and create it again."
            : RemoteRoots.NotApprovedReason, null, null);
    }

    private async Task<ProjectStorageStatus> MountCoreAsync(Entry entry, Guid ownerUserId, Guid projectId, RemoteStorageSettings storage,
        bool approved, CancellationToken cancellationToken)
    {
        if (!approved)
        {
            entry.MountedIdentity = null;
            return Publish(entry, projectId, ProjectStorageStatus.Offline, RemoteRoots.NotApprovedReason, null, null);
        }
        var kind = RemoteStorageValidation.ParseKind(storage.Kind);
        var credential = kind == RemoteStorageKind.Smb ? await credentials.ReadAsync(projectId, cancellationToken) : null;
        var validated = RemoteStorageValidation.Validate(storage, credential, settings.DeniedNetworks, settings.NodeAddresses);
        var current = Volatile.Read(ref entry.Status);
        if (current.IsOnline && entry.MountedIdentity == validated.Identity && Fresh(current)) return current;
        StorageMountStatus mounted;
        try { mounted = await helper.MountAsync(ownerUserId, projectId, storage, credential, cancellationToken); }
        catch (StorageHelperException failure)
        {
            entry.MountFailures++;
            entry.NextMountAttempt = time.GetUtcNow() + Backoff(entry.MountFailures);
            logger.LogWarning("Mounting remote storage of project {ProjectId} failed ({Code}): {Failure}", projectId, failure.Code, failure.Message);
            return Publish(entry, projectId, ProjectStorageStatus.Offline, $"The share could not be mounted: {failure.Message}", null, null);
        }
        entry.MountFailures = 0;
        entry.MountedIdentity = validated.Identity;
        if (mounted.Responsive is null)
            // Mounted, but an earlier probe still runs in the helper: nothing is known about
            // responsiveness, so the stall clock does not start.
            return Publish(entry, projectId, ProjectStorageStatus.Offline,
                $"The share is mounted but its answer is not known yet: {mounted.Detail}", null, mounted.Source);
        entry.UnresponsiveSince = mounted.Responsive == true ? null : time.GetUtcNow();
        return mounted.Responsive == true
            ? Publish(entry, projectId, ProjectStorageStatus.Online, null, mounted.ProbeMilliseconds, mounted.Source)
            : Publish(entry, projectId, ProjectStorageStatus.Offline,
                $"The share was mounted but did not answer: {mounted.Detail}", mounted.ProbeMilliseconds, mounted.Source);
    }

    private async Task<ProjectStorageStatus> CurrentAsync(Guid ownerUserId, Guid projectId, CancellationToken cancellationToken)
    {
        // Checked first, so an owner never reads the status of a project that is not theirs.
        if (!await IsRemoteAsync(ownerUserId, projectId, cancellationToken))
            return new(projectId, ProjectStorageStatus.Offline, "No remote project with this ID exists.", time.GetUtcNow(), null, null);
        var entry = Track(projectId);
        var cached = Volatile.Read(ref entry.Status);
        if (Fresh(cached)) return cached;
        // Stale or never checked: one bounded helper probe (the helper's child absorbs a stall).
        try
        {
            var status = await ProbeAsync(entry, ownerUserId, projectId, cancellationToken);
            if (status is { Mounted: true, Responsive: null })
                // An earlier probe still runs in the helper (one whose caller gave up): no new
                // fact, so the cached state stands and is not overwritten.
                return cached.CheckedAt is not null ? cached
                    : new(projectId, ProjectStorageStatus.Unknown, status.Detail ?? "A probe of the share is still running.", null, null, status.Source);
            return !status.Mounted
                // Harness itself left the share unmounted (a failed mount in backoff, a detach, a withdrawn root):
                // the reason it published then still explains the state, and "not mounted" would hide it.
                ? Publish(entry, projectId, ProjectStorageStatus.Offline, entry.MountedIdentity is null
                    && cached is { State: ProjectStorageStatus.Offline, Reason: { } known } ? known : "The share is not mounted.", null, null)
                : status.Responsive == true
                    ? Publish(entry, projectId, ProjectStorageStatus.Online, null, status.ProbeMilliseconds, status.Source)
                    : Publish(entry, projectId, ProjectStorageStatus.Offline,
                        status.Detail ?? "The share did not answer a probe.", status.ProbeMilliseconds, status.Source);
        }
        catch (StorageHelperException failure)
        {
            return Publish(entry, projectId, ProjectStorageStatus.Offline, failure.Message, null, null);
        }
    }

    // Joins the project's probe in flight or starts one. The shared probe is not bound to any one
    // caller's cancellation (the client's own deadline bounds it); each caller stops waiting on its own.
    private Task<StorageMountStatus> ProbeAsync(Entry entry, Guid ownerUserId, Guid projectId, CancellationToken cancellationToken)
    {
        Task<StorageMountStatus> probe;
        lock (entry.ProbeGate)
        {
            if (entry.Probe is not { IsCompleted: false })
                entry.Probe = helper.GetStatusAsync(ownerUserId, projectId, probe: true, CancellationToken.None);
            probe = entry.Probe;
        }
        return probe.WaitAsync(cancellationToken);
    }

    // True while the project's mount point is being removed. After the hold, a project the source
    // still has was not deleted after all, and monitoring resumes.
    private async Task<bool> RetiringAsync(Guid ownerUserId, Guid projectId, CancellationToken cancellationToken)
    {
        if (!_retiring.TryGetValue(projectId, out var since)) return false;
        if (time.GetUtcNow() - since <= RetirementHold) return true;
        if (source is not null && await source.FindAsync(ownerUserId, projectId, cancellationToken) is null) return true;
        _retiring.TryRemove(KeyValuePair.Create(projectId, since));
        return false;
    }

    private bool Fresh(ProjectStorageStatus status) =>
        status.CheckedAt is { } checkedAt && time.GetUtcNow() - checkedAt <= settings.ProbeInterval * 2;

    private static TimeSpan Backoff(int failures)
    {
        var seconds = Math.Min(MaximumMountBackoff.TotalSeconds, 10 * Math.Pow(2, Math.Min(failures - 1, 10)));
        return TimeSpan.FromSeconds(seconds);
    }

    private Entry Track(Guid projectId) =>
        projectId == Guid.Empty
            ? throw new ArgumentException("A project ID is required.", nameof(projectId))
            : _entries.GetOrAdd(projectId, id => new Entry(id));

    private ProjectStorageStatus Publish(Entry entry, Guid projectId, string state, string? reason, long? probeMilliseconds, string? source)
    {
        var status = new ProjectStorageStatus(projectId, state, reason, time.GetUtcNow(), probeMilliseconds, source);
        Volatile.Write(ref entry.Status, status);
        return status;
    }
}

/// <summary>Runs <see cref="ProjectStorage.MonitorAsync"/> every probe interval, off every request path.</summary>
internal sealed class ProjectStorageMonitor(
    ProjectStorage storage,
    IRemoteProjectSource source,
    ProjectStorageSettings settings,
    DatabaseInitializationReadiness readiness,
    TimeProvider time,
    ILogger<ProjectStorageMonitor> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await readiness.WaitAsync(stoppingToken);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var projects = await source.ListAsync(stoppingToken);
                if (projects.Count > 0) await storage.MonitorAsync(projects, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception failure)
            {
                logger.LogWarning(failure, "Remote project storage monitoring failed; it will be retried");
            }
            await Task.Delay(settings.ProbeInterval, time, stoppingToken);
        }
    }
}

/// <summary>
/// First policy of the tool dispatch chain: while a remote project's share is offline, every tool
/// call of its coding conversations is refused with the storage reason before it runs, so no tool,
/// deny-rule file read or command touches the tree (and nothing falls back to the agent workspace).
/// <c>ask_user</c> stays available so the agent can hand the situation to the user.
/// </summary>
internal sealed class ProjectStorageToolPolicy(IProjectTreeGate projectTrees) : IToolCallPolicy
{
    internal const string PolicyName = "project_storage";

    public string Name => PolicyName;

    public async ValueTask<ToolPolicyDecision> EvaluateAsync(ToolPolicySubject subject, ToolPolicyOperation operation,
        CancellationToken cancellationToken)
    {
        if (subject.ProjectId is not { } project || operation.ToolName == AskUserTool.Name) return ToolPolicyDecision.Allowed;
        // A device target touches no project tree (companion specification 17.3).
        if (operation.Device is not null && operation.Paths.Count == 0) return ToolPolicyDecision.Allowed;
        try
        {
            await projectTrees.RequireTreeAvailableAsync(subject.OwnerUserId, project, cancellationToken);
            return ToolPolicyDecision.Allowed;
        }
        catch (ProjectStorageOfflineException offline)
        {
            var error = $"{operation.ToolName} was not run: {offline.Message} " +
                (subject.Member ? "Tell your parent (team send to: parent, or your report)" : "Tell the user (ask_user or your reply)") +
                " and stop working on files until the share is back.";
            return new(new(PolicyName, error, ModelInputJson.Serialize(new { status = "refused", error, policy = PolicyName })));
        }
    }
}
