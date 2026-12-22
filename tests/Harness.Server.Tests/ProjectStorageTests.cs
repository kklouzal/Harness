using System.Runtime.Versioning;
using Harness.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Harness.Server.Tests;

[SupportedOSPlatform("linux")]
public sealed class ProjectStorageTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "harness-project-storage-tests", Guid.NewGuid().ToString("N"));
    private readonly Guid _owner = Guid.NewGuid();
    private readonly Guid _project = Guid.NewGuid();
    private readonly ManualClock _clock = new(new DateTimeOffset(2026, 10, 26, 12, 0, 0, TimeSpan.Zero));
    private readonly FakeHelper _helper = new();
    private readonly Approvals _approvals = new();
    private readonly ProjectStorageCredentialStore _credentials;
    private readonly ProjectStorage _storage;
    private static readonly RemoteStorageSettings Nfs = new("nfs", "nas.lan", Export: "/exports/code");
    private static readonly RemoteStorageSettings Smb = new("smb", "files.lan", Share: "code");

    public ProjectStorageTests()
    {
        _credentials = new ProjectStorageCredentialStore(Path.Combine(_root, "credentials"));
        _storage = Storage();
    }

    private ProjectStorage Storage(IRemoteProjectSource? source = null) => new(_helper, _credentials,
        new(StorageHelperProtocol.DefaultSocketPath, StorageHelperProtocol.DefaultTokenPath, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30)),
        _approvals, _clock, NullLogger<ProjectStorage>.Instance, source);

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task EnsureMountedRecordsOnlineAndIsIdempotentWhileFresh()
    {
        Assert.Equal(ProjectStorageStatus.Unknown, _storage.GetStatus(_project).State);
        var status = await _storage.EnsureMountedAsync(_owner, _project, Nfs, TestContext.Current.CancellationToken);

        Assert.True(status.IsOnline);
        Assert.Equal("nas.lan:/exports/code", status.Source);
        Assert.Equal(status, _storage.GetStatus(_project));
        Assert.True(await _storage.IsAvailableAsync(_owner, _project, TestContext.Current.CancellationToken));
        await _storage.RequireAvailableAsync(_owner, _project, TestContext.Current.CancellationToken);
        await _storage.EnsureMountedAsync(_owner, _project, Nfs, TestContext.Current.CancellationToken);
        Assert.Equal(1, _helper.Mounts);
        Assert.Equal(0, _helper.Probes); // Fresh cached state answers without contacting the helper.

        _clock.Advance(TimeSpan.FromSeconds(21));
        Assert.True(await _storage.IsAvailableAsync(_owner, _project, TestContext.Current.CancellationToken));
        Assert.Equal(1, _helper.Probes);
    }

    [Fact]
    public async Task UnreachableShareOrHelperLeavesTheProjectOfflineWithAReason()
    {
        _helper.MountFailure = new StorageHelperException(StorageHelperProtocol.OperationTimeout, "Mounting nas.lan:/exports/code did not finish within 30 s.");
        var offline = await Assert.ThrowsAsync<ProjectStorageOfflineException>(() =>
            _storage.EnsureMountedAsync(_owner, _project, Nfs, TestContext.Current.CancellationToken));
        Assert.Contains("did not finish within 30 s", offline.Reason, StringComparison.Ordinal);
        Assert.Contains("never falls back to local storage", offline.Message, StringComparison.Ordinal);
        Assert.Equal(ProjectStorageStatus.Offline, _storage.GetStatus(_project).State);
        Assert.False(await _storage.IsAvailableAsync(_owner, _project, TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<ProjectStorageOfflineException>(() =>
            _storage.RequireAvailableAsync(_owner, _project, TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<ProjectStorageOfflineException>(() =>
            _storage.CheckGitCompatibilityAsync(_owner, _project, TestContext.Current.CancellationToken));

        _helper.StatusFailure = new StorageHelperException(StorageHelperException.Unavailable, "The storage-mount helper is unavailable: connection refused");
        _clock.Advance(TimeSpan.FromMinutes(1));
        Assert.False(await _storage.IsAvailableAsync(_owner, _project, TestContext.Current.CancellationToken));
        Assert.Contains("helper is unavailable", _storage.GetStatus(_project).Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task InvalidSettingsAndMissingSmbCredentialsFailBeforeTheHelper()
    {
        var invalid = await Assert.ThrowsAsync<RemoteStorageValidationException>(() =>
            _storage.EnsureMountedAsync(_owner, _project, Nfs with { Options = ["soft"] }, TestContext.Current.CancellationToken));
        Assert.Equal("options", invalid.Field);
        var missing = await Assert.ThrowsAsync<RemoteStorageValidationException>(() =>
            _storage.EnsureMountedAsync(_owner, _project, Smb, TestContext.Current.CancellationToken));
        Assert.Equal("credential", missing.Field);
        Assert.Equal(0, _helper.Mounts);

        await _credentials.UpdateAsync(_project, new("replace", "harness", "p,a=ss w0rd"), TestContext.Current.CancellationToken);
        Assert.True((await _storage.EnsureMountedAsync(_owner, _project, Smb, TestContext.Current.CancellationToken)).IsOnline);
        Assert.Equal(new SmbCredential("harness", "p,a=ss w0rd"), _helper.LastCredential);
    }

    [Fact]
    public async Task MonitorMarksASilentShareOfflineThenForceDetachesItAfterTheStallBound()
    {
        var projects = new[] { new RemoteProject(_owner, _project, Nfs) };
        await _storage.MonitorAsync(projects, TestContext.Current.CancellationToken);
        Assert.True(_storage.GetStatus(_project).IsOnline);
        Assert.Equal(1, _helper.Mounts);

        _helper.Responsive = false;
        await _storage.MonitorAsync(projects, TestContext.Current.CancellationToken);
        var silent = _storage.GetStatus(_project);
        Assert.Equal(ProjectStorageStatus.Offline, silent.State);
        Assert.Contains("has not answered", silent.Reason, StringComparison.Ordinal);
        Assert.Equal(0, _helper.ForcedUnmounts);

        _clock.Advance(TimeSpan.FromSeconds(29));
        await _storage.MonitorAsync(projects, TestContext.Current.CancellationToken);
        Assert.Equal(0, _helper.ForcedUnmounts);
        _clock.Advance(TimeSpan.FromSeconds(1));
        await _storage.MonitorAsync(projects, TestContext.Current.CancellationToken);
        Assert.Equal(1, _helper.ForcedUnmounts);
        var detached = _storage.GetStatus(_project);
        Assert.Equal(ProjectStorageStatus.Offline, detached.State);
        Assert.Contains("detached it and its in-flight file operations failed", detached.Reason, StringComparison.Ordinal);
        Assert.False(_helper.Mounted);

        // The next pass remounts once the server answers again.
        _helper.Responsive = true;
        await _storage.MonitorAsync(projects, TestContext.Current.CancellationToken);
        Assert.True(_storage.GetStatus(_project).IsOnline);
        Assert.Equal(2, _helper.Mounts);
    }

    [Fact]
    public async Task CheckNowMountsAtOnceDuringBackoffAndRequestProbesKeepTheMountFailureReason()
    {
        var projects = new[] { new RemoteProject(_owner, _project, Nfs) };
        _helper.MountFailure = new StorageHelperException(StorageHelperProtocol.MountFailed, "mount.nfs: access denied by server");
        await _storage.MonitorAsync(projects, TestContext.Current.CancellationToken);
        Assert.Contains("access denied by server", _storage.GetStatus(_project).Reason, StringComparison.Ordinal);
        Assert.Equal(1, _helper.MountAttempts);

        // The cached state went stale during the backoff: a request-path probe sees "not mounted" and must not
        // replace the helper's reason with it.
        _clock.Advance(TimeSpan.FromSeconds(21));
        _helper.MountFailure = new StorageHelperException(StorageHelperProtocol.MountFailed, "mount.nfs: still denied");
        for (var failures = 0; failures < 4; failures++)
        {
            await _storage.MonitorAsync(projects, TestContext.Current.CancellationToken);
            _clock.Advance(TimeSpan.FromSeconds(100));
        }
        var attempts = _helper.MountAttempts;
        Assert.False(await _storage.IsAvailableAsync(_owner, _project, TestContext.Current.CancellationToken));
        Assert.Contains("still denied", _storage.GetStatus(_project).Reason, StringComparison.Ordinal);
        Assert.Equal(attempts, _helper.MountAttempts);

        // Check now: the mount is tried at once, inside the backoff, and its failure is the published reason.
        _helper.MountFailure = new StorageHelperException(StorageHelperProtocol.MountFailed, "mount.nfs: denied again");
        var failed = await _storage.CheckNowAsync(_owner, _project, Nfs, TestContext.Current.CancellationToken);
        Assert.Equal(attempts + 1, _helper.MountAttempts);
        Assert.Equal(ProjectStorageStatus.Offline, failed.State);
        Assert.Contains("denied again", failed.Reason, StringComparison.Ordinal);

        // Once the server allows it, Check now brings the share online without waiting for the monitor.
        _helper.MountFailure = null;
        var online = await _storage.CheckNowAsync(_owner, _project, Nfs, TestContext.Current.CancellationToken);
        Assert.True(online.IsOnline);
        Assert.Equal(online, _storage.GetStatus(_project));

        // A fresh online state is still probed (the cache does not answer a Check now), and nothing is mounted twice.
        var probes = _helper.Probes;
        var mounts = _helper.Mounts;
        Assert.True((await _storage.CheckNowAsync(_owner, _project, Nfs, TestContext.Current.CancellationToken)).IsOnline);
        Assert.Equal((probes + 1, mounts), (_helper.Probes, _helper.Mounts));

        // A share unmounted behind a fresh online state of the same identity is mounted again, not answered from the cache.
        _helper.Mounted = false;
        Assert.True((await _storage.CheckNowAsync(_owner, _project, Nfs, TestContext.Current.CancellationToken)).IsOnline);
        Assert.Equal(mounts + 1, _helper.Mounts);
        mounts = _helper.Mounts;

        // Outside the approved roots nothing is mounted.
        _helper.Mounted = false;
        _approvals.Roots = [];
        var withdrawn = await _storage.CheckNowAsync(_owner, _project, Nfs, TestContext.Current.CancellationToken);
        Assert.Equal(RemoteRoots.NotApprovedReason, withdrawn.Reason);
        Assert.Equal(mounts, _helper.Mounts);
    }

    [Fact]
    public async Task MonitorRemountsMissingSharesWithBackoffAndForgetsUnlistedProjects()
    {
        var projects = new[] { new RemoteProject(_owner, _project, Nfs) };
        _helper.MountFailure = new StorageHelperException(StorageHelperProtocol.MountFailed, "Mounting failed: access denied by server");
        await _storage.MonitorAsync(projects, TestContext.Current.CancellationToken);
        await _storage.MonitorAsync(projects, TestContext.Current.CancellationToken);
        Assert.Equal(1, _helper.MountAttempts);
        Assert.Contains("access denied", _storage.GetStatus(_project).Reason, StringComparison.Ordinal);

        _clock.Advance(TimeSpan.FromSeconds(10));
        await _storage.MonitorAsync(projects, TestContext.Current.CancellationToken);
        Assert.Equal(2, _helper.MountAttempts);
        _clock.Advance(TimeSpan.FromSeconds(10));
        await _storage.MonitorAsync(projects, TestContext.Current.CancellationToken);
        Assert.Equal(2, _helper.MountAttempts); // Second failure doubled the backoff to 20 s.

        _helper.MountFailure = null;
        _clock.Advance(TimeSpan.FromSeconds(10));
        await _storage.MonitorAsync(projects, TestContext.Current.CancellationToken);
        Assert.True(_storage.GetStatus(_project).IsOnline);

        await _storage.MonitorAsync([], TestContext.Current.CancellationToken);
        Assert.Equal(ProjectStorageStatus.Unknown, _storage.GetStatus(_project).State);
    }

    [Fact]
    public async Task OneFailingProjectDoesNotEndTheMonitorPassForTheOthers()
    {
        var broken = Guid.NewGuid();
        // For example an unreadable credential file or settings that no longer validate.
        _helper.StatusThrows = project => project == broken ? new InvalidOperationException("The stored credential is corrupt.") : null;
        await _storage.MonitorAsync([new(_owner, broken, Nfs), new(_owner, _project, Nfs)], TestContext.Current.CancellationToken);

        Assert.True(_storage.GetStatus(_project).IsOnline);
        var failed = _storage.GetStatus(broken);
        Assert.Equal(ProjectStorageStatus.Offline, failed.State);
        Assert.Contains("credential is corrupt", failed.Reason, StringComparison.Ordinal);

        var missing = Guid.NewGuid(); // An SMB project without its credential: validation fails in the pass.
        _helper.StatusThrows = null;
        _helper.Mounted = false;
        await _storage.MonitorAsync([new(_owner, missing, Smb)], TestContext.Current.CancellationToken);
        Assert.Contains("could not check or mount", _storage.GetStatus(missing).Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AProjectWithUnreadableStoredSettingsIsOfflineWithItsReasonAndOthersStillMount()
    {
        var damaged = Guid.NewGuid();
        _helper.Mounted = false;
        // The fake helper's mount state is shared by all projects, so each pass names one project.
        await _storage.MonitorAsync([new(_owner, damaged, null, "'$.kind' is not a string")], TestContext.Current.CancellationToken);
        var status = _storage.GetStatus(damaged);
        Assert.Equal(ProjectStorageStatus.Offline, status.State);
        Assert.Contains("stored storage settings could not be read", status.Reason, StringComparison.Ordinal);
        Assert.Contains("'$.kind' is not a string", status.Reason, StringComparison.Ordinal);
        Assert.Equal(0, _helper.Mounts);

        await _storage.MonitorAsync([new(_owner, _project, Nfs)], TestContext.Current.CancellationToken);
        Assert.Equal(1, _helper.Mounts);
        Assert.True(_storage.GetStatus(_project).IsOnline);
    }

    [Fact]
    public async Task AProjectWhoseMountPointIsBeingRemovedIsNotRemountedByAStalePass()
    {
        var source = new ListedSource([new(_owner, _project, Nfs)]);
        var storage = Storage(source);
        var listed = new[] { new RemoteProject(_owner, _project, Nfs) };
        await storage.MonitorAsync(listed, TestContext.Current.CancellationToken);
        Assert.Equal(1, _helper.Mounts);

        // Deletion unmounts inside its transaction; a pass that listed the project before the commit runs after it.
        await storage.UnmountAsync(_owner, _project, removeMountPoint: true, TestContext.Current.CancellationToken);
        await storage.MonitorAsync(listed, TestContext.Current.CancellationToken);
        Assert.Equal(1, _helper.Mounts);
        Assert.Contains("being deleted", storage.GetStatus(_project).Reason, StringComparison.Ordinal);

        // A deletion that was refused or rolled back leaves the project, which is mounted again after the hold.
        _clock.Advance(ProjectStorage.RetirementHold + TimeSpan.FromSeconds(1));
        await storage.MonitorAsync(listed, TestContext.Current.CancellationToken);
        Assert.Equal(2, _helper.Mounts);
        Assert.True(storage.GetStatus(_project).IsOnline);
    }

    [Fact]
    public async Task ConcurrentRequestsShareOneProbeAndARunningEarlierProbeIsNotOffline()
    {
        await _storage.EnsureMountedAsync(_owner, _project, Nfs, TestContext.Current.CancellationToken);
        _clock.Advance(TimeSpan.FromSeconds(21));
        _helper.ProbeRelease = new TaskCompletionSource();
        var first = _storage.IsAvailableAsync(_owner, _project, TestContext.Current.CancellationToken);
        var second = _storage.IsAvailableAsync(_owner, _project, TestContext.Current.CancellationToken);
        _helper.ProbeRelease.SetResult();
        Assert.True(await first);
        Assert.True(await second);
        Assert.Equal(1, _helper.Probes);

        // The helper reports an earlier probe still running: no new fact, the known state stands.
        _helper.ProbeRelease = null;
        _helper.EarlierProbeRunning = true;
        _clock.Advance(TimeSpan.FromSeconds(21));
        await _storage.RequireAvailableAsync(_owner, _project, TestContext.Current.CancellationToken);
        Assert.True(_storage.GetStatus(_project).IsOnline);
    }

    [Fact]
    public async Task UnmountForgetsTheProjectWhenItsMountPointIsRemoved()
    {
        await _storage.EnsureMountedAsync(_owner, _project, Nfs, TestContext.Current.CancellationToken);
        var kept = await _storage.UnmountAsync(_owner, _project, removeMountPoint: false, TestContext.Current.CancellationToken);
        Assert.True(kept.WasMounted);
        Assert.Equal(ProjectStorageStatus.Offline, _storage.GetStatus(_project).State);

        await _storage.EnsureMountedAsync(_owner, _project, Nfs, TestContext.Current.CancellationToken);
        await _storage.UnmountAsync(_owner, _project, removeMountPoint: true, TestContext.Current.CancellationToken);
        Assert.Equal(ProjectStorageStatus.Unknown, _storage.GetStatus(_project).State);
        Assert.Equal(0, _helper.ForcedUnmounts);
    }

    [Fact]
    public async Task CredentialStoreIsWriteOnlyPrivateAndAtomic()
    {
        var view = await _credentials.GetViewAsync(_project, TestContext.Current.CancellationToken);
        Assert.False(view.Configured);
        var stored = await _credentials.UpdateAsync(_project, new("replace", "harness", "s3cret,=x", "WORKGROUP"),
            TestContext.Current.CancellationToken);
        Assert.Equal(new SmbCredentialView(true, "harness", "WORKGROUP"), stored);
        var file = Assert.Single(Directory.GetFiles(Path.Combine(_root, "credentials")));
        Assert.Equal(_project.ToString("N") + ".json", Path.GetFileName(file));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(file));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
            File.GetUnixFileMode(Path.Combine(_root, "credentials")));
        Assert.DoesNotContain("s3cret", stored.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("s3cret", new SmbCredentialUpdate("replace", "harness", "s3cret").ToString(), StringComparison.Ordinal);

        Assert.Equal(stored, await _credentials.UpdateAsync(_project, new(), TestContext.Current.CancellationToken));
        Assert.Equal(new SmbCredential("harness", "s3cret,=x", "WORKGROUP"), await _credentials.ReadAsync(_project, TestContext.Current.CancellationToken));
        await _credentials.UpdateAsync(_project, new("replace", "other", "next"), TestContext.Current.CancellationToken);
        Assert.Equal(new SmbCredential("other", "next"), await _credentials.ReadAsync(_project, TestContext.Current.CancellationToken));
        Assert.Single(Directory.GetFiles(Path.Combine(_root, "credentials")));

        Assert.Equal("credential.action", (await Assert.ThrowsAsync<RemoteStorageValidationException>(() =>
            _credentials.UpdateAsync(_project, new("keep", Password: "x"), TestContext.Current.CancellationToken))).Field);
        Assert.Equal("credential.action", (await Assert.ThrowsAsync<RemoteStorageValidationException>(() =>
            _credentials.UpdateAsync(_project, new("set", "u", "p"), TestContext.Current.CancellationToken))).Field);
        Assert.Equal("credential.password", (await Assert.ThrowsAsync<RemoteStorageValidationException>(() =>
            _credentials.UpdateAsync(_project, new("replace", "u", "two\nlines"), TestContext.Current.CancellationToken))).Field);
        Assert.Equal(new SmbCredential("other", "next"), await _credentials.ReadAsync(_project, TestContext.Current.CancellationToken));

        // A process that ended before publishing leaves the password behind; removal takes that too, never another project's.
        var unpublished = Path.Combine(_root, "credentials", $".{_project:N}.{Guid.NewGuid():N}.tmp");
        var another = Path.Combine(_root, "credentials", $".{Guid.NewGuid():N}.{Guid.NewGuid():N}.tmp");
        await File.WriteAllTextAsync(unpublished, "s3cret", TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(another, "s3cret", TestContext.Current.CancellationToken);
        Assert.Equal(new SmbCredentialView(false, null, null),
            await _credentials.UpdateAsync(_project, new("remove"), TestContext.Current.CancellationToken));
        Assert.Equal([another], Directory.GetFiles(Path.Combine(_root, "credentials")));
        File.Delete(another);
        Assert.Empty(Directory.GetFiles(Path.Combine(_root, "credentials")));
        Assert.Null(await _credentials.ReadAsync(_project, TestContext.Current.CancellationToken));
        await _credentials.RemoveAsync(_project, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task CredentialStoreRefusesCorruptFilesAndExposedLocations()
    {
        Directory.CreateDirectory(Path.Combine(_root, "credentials"));
        File.WriteAllText(Path.Combine(_root, "credentials", _project.ToString("N") + ".json"), "{\"version\":2,\"username\":\"u\",\"password\":\"p\"}");
        await Assert.ThrowsAsync<InvalidOperationException>(() => _credentials.ReadAsync(_project, TestContext.Current.CancellationToken));
        File.WriteAllText(Path.Combine(_root, "credentials", _project.ToString("N") + ".json"), "not json");
        await Assert.ThrowsAsync<InvalidOperationException>(() => _credentials.ReadAsync(_project, TestContext.Current.CancellationToken));

        IConfiguration Configuration(string path) => new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ProjectStorage:CredentialPath"] = path,
            ["Workspaces:RootPath"] = "/var/lib/harness/workspaces"
        }).Build();
        Assert.Throws<InvalidOperationException>(() => new ProjectStorageCredentialStore(Configuration("/var/lib/harness/workspaces/credentials")));
        Assert.Throws<InvalidOperationException>(() => new ProjectStorageCredentialStore(Configuration("/run/harness-storage/credentials")));
        Assert.Throws<InvalidOperationException>(() => new ProjectStorageCredentialStore(Configuration("/run/hc/credentials")));
        Assert.Throws<InvalidOperationException>(() => new ProjectStorageCredentialStore(Configuration("relative")));
        _ = new ProjectStorageCredentialStore(Configuration(ProjectStorageCredentialStore.DefaultPath));
    }

    [Fact]
    public async Task TreeGatePassesLocalProjectsWithoutTheHelperAndRefusesOfflineRemoteOnes()
    {
        var remote = Guid.NewGuid();
        var source = new ListedSource([new(_owner, remote, Nfs)]);
        var storage = Storage(source);
        IProjectTreeGate gate = storage;

        await gate.RequireTreeAvailableAsync(_owner, _project, TestContext.Current.CancellationToken);
        await gate.RequireTreeAvailableAsync(_owner, _project, TestContext.Current.CancellationToken);
        Assert.Equal(0, _helper.Probes);
        Assert.Equal(1, source.Lookups); // A project's kind is cached: it never changes after creation.

        var offline = await Assert.ThrowsAsync<ProjectStorageOfflineException>(() =>
            gate.RequireTreeAvailableAsync(_owner, remote, TestContext.Current.CancellationToken));
        Assert.Equal(remote, offline.ProjectId);
        Assert.Contains("not mounted", offline.Reason, StringComparison.Ordinal);
        // Another owner naming this project finds no remote project of theirs and reads nothing of its status.
        var probes = _helper.Probes;
        Assert.False(await storage.IsAvailableAsync(Guid.NewGuid(), remote, TestContext.Current.CancellationToken));
        Assert.Equal(probes, _helper.Probes);
        Assert.Equal([(_owner, remote)], source.Found.Where(found => found.Project == remote).Take(1));

        await storage.EnsureMountedAsync(_owner, remote, Nfs, TestContext.Current.CancellationToken);
        await gate.RequireTreeAvailableAsync(_owner, remote, TestContext.Current.CancellationToken);

        var policy = new ProjectStorageToolPolicy(gate);
        var subject = new ToolPolicySubject(_owner, Guid.NewGuid(), Guid.NewGuid(), "/w", remote);
        Assert.Null((await policy.EvaluateAsync(subject, new(FileTools.ReadName, null, []), TestContext.Current.CancellationToken)).Refusal);
        _helper.Responsive = false;
        _clock.Advance(TimeSpan.FromMinutes(1));
        var refused = await policy.EvaluateAsync(subject, new(ExecTool.Name, "ls", []), TestContext.Current.CancellationToken);
        Assert.Equal(ProjectStorageToolPolicy.PolicyName, refused.Refusal?.Policy);
        Assert.Contains("exec was not run", refused.Refusal!.Error, StringComparison.Ordinal);
        Assert.Null((await policy.EvaluateAsync(subject, new(AskUserTool.Name, null, []), TestContext.Current.CancellationToken)).Refusal);
        Assert.Null((await policy.EvaluateAsync(subject with { ProjectId = null }, new(ExecTool.Name, "ls", []),
            TestContext.Current.CancellationToken)).Refusal);

        storage.Forget(_owner, remote);
        Assert.Equal(ProjectStorageStatus.Unknown, storage.GetStatus(remote).State);
    }

    [Fact]
    public async Task GitEngineAndRootResolverRefuseAnOfflineProjectBeforeTouchingIt()
    {
        var project = Guid.NewGuid();
        var gate = new OfflineGate();
        var engine = new GitEngine(new GitRunnerClient(new TestOwnerRuntimes(new NoopExecRuntime())), _clock, gate);
        await Assert.ThrowsAsync<ProjectStorageOfflineException>(() =>
            engine.RunAsync(ExecRootDescriptor.Project(TestWorkspaces.Owner, Guid.NewGuid(), project), ["status"], token: TestContext.Current.CancellationToken));
        // The gate is asked with the owner the caller holds: the root's.
        Assert.Equal([(TestWorkspaces.Owner, project)], gate.Checked);

        var conversation = Guid.NewGuid();
        var owner = Guid.NewGuid();
        var resolver = new ExecutionRootResolver(TestWorkspaces.Create(_root), new BoundSource(project, conversation), gate);
        await Assert.ThrowsAsync<ProjectStorageOfflineException>(() =>
            resolver.ResolveAsync(owner, Guid.NewGuid(), conversation, TestContext.Current.CancellationToken));
        Assert.Equal(ExecutionRootKind.Agent, (await resolver.ResolveAsync(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            TestContext.Current.CancellationToken)).Kind);
        Assert.Equal([(TestWorkspaces.Owner, project), (owner, project)], gate.Checked);
    }

    [Fact]
    public async Task NothingOutsideTheOwnersApprovedRootsIsMountedAndAWithdrawnRootUnmountsAtTheNextPass()
    {
        // Another account's export on the same server: refused before the helper is asked anything.
        var foreign = Nfs with { Export = "/exports/alice" };
        var refused = await Assert.ThrowsAsync<ProjectStorageOfflineException>(() =>
            _storage.EnsureMountedAsync(_owner, _project, foreign, TestContext.Current.CancellationToken));
        Assert.Equal(RemoteRoots.NotApprovedReason, refused.Reason);
        await _storage.MonitorAsync([new(_owner, _project, foreign)], TestContext.Current.CancellationToken);
        Assert.Equal((0, 0), (_helper.MountAttempts, _helper.Probes));
        await Assert.ThrowsAsync<RemoteStorageValidationException>(() =>
            _storage.RequireApprovedAsync(_owner, foreign, TestContext.Current.CancellationToken));
        await _storage.RequireApprovedAsync(_owner, Nfs with { Subdirectory = "team" }, TestContext.Current.CancellationToken);

        var listed = new[] { new RemoteProject(_owner, _project, Nfs) };
        await _storage.MonitorAsync(listed, TestContext.Current.CancellationToken);
        Assert.True(_storage.GetStatus(_project).IsOnline);

        // The Administrator withdraws the root: the next pass unmounts without probing, and nothing remounts it.
        _approvals.Roots = [];
        var probes = _helper.Probes;
        await _storage.MonitorAsync(listed, TestContext.Current.CancellationToken);
        Assert.False(_helper.Mounted);
        Assert.Equal(probes, _helper.Probes);
        Assert.Equal((ProjectStorageStatus.Offline, RemoteRoots.NotApprovedReason), (_storage.GetStatus(_project).State, _storage.GetStatus(_project).Reason));
        await Assert.ThrowsAsync<ProjectStorageOfflineException>(() =>
            _storage.RequireAvailableAsync(_owner, _project, TestContext.Current.CancellationToken));
        _clock.Advance(TimeSpan.FromMinutes(10));
        await _storage.MonitorAsync(listed, TestContext.Current.CancellationToken);
        Assert.Equal(1, _helper.MountAttempts);

        // Approved again: mounted again.
        _approvals.Roots = [Approvals.NfsRoot];
        await _storage.MonitorAsync(listed, TestContext.Current.CancellationToken);
        Assert.True(_storage.GetStatus(_project).IsOnline);
        Assert.Equal(2, _helper.MountAttempts);
    }

    private sealed class Approvals : IRemoteRootApprovals
    {
        internal static readonly RemoteStorageLocation NfsRoot = new(RemoteStorageKind.Nfs, "nas.lan", "/exports/code", "");
        internal IReadOnlyList<RemoteStorageLocation> Roots = [NfsRoot, new(RemoteStorageKind.Smb, "files.lan", "code", "")];

        public Task<IReadOnlyList<RemoteStorageLocation>> RootsAsync(Guid owner, CancellationToken cancellationToken) => Task.FromResult(Roots);
    }

    private sealed class OfflineGate : IProjectTreeGate
    {
        internal List<(Guid Owner, Guid Project)> Checked { get; } = [];

        public Task RequireTreeAvailableAsync(Guid ownerUserId, Guid projectId, CancellationToken cancellationToken)
        {
            Checked.Add((ownerUserId, projectId));
            throw new ProjectStorageOfflineException(projectId, "The share is not mounted.");
        }
    }

    private sealed class BoundSource(Guid project, Guid conversation) : ICodingRootSource
    {
        public Task<CodingRootBinding?> FindCodingConversationAsync(Guid ownerUserId, Guid conversationId, CancellationToken cancellationToken) =>
            Task.FromResult(conversationId == conversation ? new CodingRootBinding(project, conversation, CodingMode.Build) : null);

        public Task<Guid?> FindSubagentParentAsync(Guid ownerUserId, Guid conversationId, CancellationToken cancellationToken) =>
            Task.FromResult<Guid?>(null);
    }

    private sealed class ListedSource(IReadOnlyList<RemoteProject> projects) : IRemoteProjectSource
    {
        internal int Lookups;
        internal List<(Guid Owner, Guid Project)> Found { get; } = [];

        public Task<IReadOnlyList<RemoteProject>> ListAsync(CancellationToken cancellationToken) => Task.FromResult(projects);

        public Task<RemoteProject?> FindAsync(Guid ownerUserId, Guid projectId, CancellationToken cancellationToken)
        {
            Lookups++;
            Found.Add((ownerUserId, projectId));
            return Task.FromResult(projects.FirstOrDefault(project => project.OwnerUserId == ownerUserId && project.ProjectId == projectId));
        }
    }

    [Fact]
    public void SettingsComeFromConfigurationWithBoundedIntervals()
    {
        static IConfiguration Configuration(params (string Key, string Value)[] values) =>
            new ConfigurationBuilder().AddInMemoryCollection(values.Select(value => KeyValuePair.Create(value.Key, (string?)value.Value))).Build();

        var defaults = ProjectStorageSettings.FromConfiguration(Configuration());
        Assert.Equal(StorageHelperProtocol.DefaultSocketPath, defaults.HelperSocketPath);
        Assert.Equal(StorageHelperProtocol.DefaultTokenPath, defaults.HelperTokenPath);
        Assert.Equal(TimeSpan.FromSeconds(10), defaults.ProbeInterval);
        Assert.Equal(TimeSpan.FromSeconds(30), defaults.StallAbortAfter);
        Assert.Equal(TimeSpan.FromSeconds(60), ProjectStorageSettings.FromConfiguration(
            Configuration(("ProjectStorage:StallAbortSeconds", "60"))).StallAbortAfter);
        Assert.Throws<InvalidOperationException>(() => ProjectStorageSettings.FromConfiguration(Configuration(("ProjectStorage:StallAbortSeconds", "5"))));
        Assert.Throws<InvalidOperationException>(() => ProjectStorageSettings.FromConfiguration(Configuration(("ProjectStorage:ProbeIntervalSeconds", "ten"))));
        Assert.Throws<InvalidOperationException>(() => ProjectStorageSettings.FromConfiguration(Configuration(("ProjectStorage:HelperSocketPath", "helper.sock"))));
    }

    private sealed class ManualClock(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;
        public override DateTimeOffset GetUtcNow() => _now;
        internal void Advance(TimeSpan by) => _now += by;
    }

    private sealed class FakeHelper : IStorageHelper
    {
        public Task<StorageOwnerRetirement> RetireOwnerAsync(Guid ownerId, CancellationToken cancellationToken) => Task.FromResult(new StorageOwnerRetirement(ownerId, 0));
        internal bool Mounted;
        internal bool Responsive = true;
        internal int Mounts;
        internal int MountAttempts;
        internal int Probes;
        internal int ForcedUnmounts;
        internal StorageHelperException? MountFailure;
        internal StorageHelperException? StatusFailure;
        internal Func<Guid, Exception?>? StatusThrows;
        internal TaskCompletionSource? ProbeRelease;
        internal bool EarlierProbeRunning;
        internal SmbCredential? LastCredential;
        private string? _source;

        public Task<StorageMountStatus> MountAsync(Guid ownerId, Guid projectId, RemoteStorageSettings settings, SmbCredential? credential, CancellationToken cancellationToken)
        {
            MountAttempts++;
            if (MountFailure is not null) throw MountFailure;
            Mounts++;
            Mounted = true;
            LastCredential = credential;
            _source = RemoteStorageValidation.Validate(settings, credential).Source;
            return Task.FromResult(Status(projectId, probed: true));
        }

        public async Task<StorageMountStatus> GetStatusAsync(Guid ownerId, Guid projectId, bool probe, CancellationToken cancellationToken)
        {
            if (StatusFailure is not null) throw StatusFailure;
            if (StatusThrows?.Invoke(projectId) is { } failure) throw failure;
            if (probe) Interlocked.Increment(ref Probes);
            if (ProbeRelease is { } release) await release.Task.WaitAsync(cancellationToken);
            var status = Status(projectId, probe);
            return EarlierProbeRunning && status.Mounted
                ? status with { Responsive = null, Detail = "A previous probe of this share is still running." }
                : status;
        }


        public Task<StorageUnmountResult> UnmountAsync(Guid ownerId, Guid projectId, bool force, bool removeMountPoint, CancellationToken cancellationToken)
        {
            var was = Mounted;
            Mounted = false;
            if (force) ForcedUnmounts++;
            return Task.FromResult(new StorageUnmountResult(projectId, was, force, removeMountPoint, null));
        }

        public Task<GitCompatibilityReport> CheckGitCompatibilityAsync(Guid ownerId, Guid projectId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        private StorageMountStatus Status(Guid projectId, bool probed) => Mounted
            ? new(projectId, true, "nfs4", _source, probed ? Responsive : null, 3,
                Responsive ? null : "The share did not answer a filesystem query within 5 s.")
            : new(projectId, false, null, null, null, null, null);
    }
}
