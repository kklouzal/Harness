using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using Harness.Storage;
using Harness.StorageHelper;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Harness.Server.Tests;

/// <summary>
/// The storage-mount helper without root: fake mount/umount executables and an in-memory mount
/// table exercise the orchestration, real child processes exercise the bounds, and a real Unix
/// socket carries the client/helper protocol. Real NFS/SMB mounts are scripts/test-storage-helper.
/// </summary>
[SupportedOSPlatform("linux")]
public sealed class StorageHelperTests : IDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "harness-storage-helper-tests", Guid.NewGuid().ToString("N"));
    private readonly Guid _owner = Guid.NewGuid();
    private readonly Guid _project = Guid.NewGuid();
    private readonly FakeMounts _mounts;
    private readonly CredentialFiles _credentials;

    public StorageHelperTests()
    {
        // As deployment provisioning and the server leave it: the marker, users, and this owner's directory.
        Directory.CreateDirectory(Path.Combine(Options.UsersDirectory, _owner.ToString("D")));
        File.WriteAllText(Path.Combine(Options.WorkspaceRoot, StoreLayout.BackingMarkerName), "");
        Directory.CreateDirectory(Path.Combine(_root, "credentials"));
        WorkspaceLayout.Secure(Options); // As the helper does at start.
        _credentials = new CredentialFiles(Path.Combine(_root, "credentials"), requireRootOwnedTmpfs: false);
        _mounts = new FakeMounts();
    }

    public void Dispose()
    {
        foreach (var owner in Directory.EnumerateDirectories(Options.UsersDirectory))
            if (Directory.Exists(Path.Combine(owner, "projects")))
                foreach (var directory in Directory.EnumerateDirectories(Path.Combine(owner, "projects")))
                    File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        Directory.Delete(_root, recursive: true);
    }

    private StorageHelperOptions Options => new(Path.Combine(_root, "workspaces"),
        "/fake/mount.nfs", "/fake/mount.cifs", "/fake/umount", "/fake/stat", "/fake/setpriv")
    {
        GuardUserId = (int)Native.EffectiveUserId,
        GuardGroupId = (int)Native.EffectiveGroupId,
        WorkspaceGroupId = (int)Native.EffectiveGroupId,
        GuardMode = UnixFileMode.UserRead | UnixFileMode.UserExecute,
        Resolve = (host, _) => Task.FromResult(Hosts.TryGetValue(host, out var addresses) ? addresses
            : throw new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.HostNotFound))
    };

    // Fixture DNS: the shares live on the LAN (allowed); the others exercise the address policy.
    private static readonly Dictionary<string, System.Net.IPAddress[]> Hosts = new(StringComparer.Ordinal)
    {
        ["nas.lan"] = [System.Net.IPAddress.Parse("192.168.10.5")],
        ["files.lan"] = [System.Net.IPAddress.Parse("192.168.10.6")],
        ["dual.lan"] = [System.Net.IPAddress.Parse("fd12::5"), System.Net.IPAddress.Parse("192.168.10.7")],
        ["v6only.lan"] = [System.Net.IPAddress.Parse("fd12::6")],
        ["mixed.lan"] = [System.Net.IPAddress.Parse("192.168.10.8"), System.Net.IPAddress.Parse("127.0.0.1")],
        ["cluster.lan"] = [System.Net.IPAddress.Parse("10.96.0.10")]
    };

    private const UnixFileMode SharedMode = UnixFileMode.StickyBit | UnixFileMode.UserRead | UnixFileMode.UserWrite
        | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute;

    private string Target => Options.Target(_owner, _project);
    private string OwnerProjects => Path.Combine(Options.UsersDirectory, _owner.ToString("D"), "projects");

    private MountManager Manager(StorageHelperOptions? options = null) =>
        new(options ?? Options, _mounts, _mounts.Read, _credentials, NullLogger.Instance);

    private static StorageMountRequest NfsRequest(string export = "/exports/code") =>
        new(new("nfs", "nas.lan", Export: export), null);

    private static StorageMountRequest SmbRequest() =>
        new(new("smb", "files.lan", Share: "code"), new SmbCredential("harness", "p,a=ss w0rd"));

    [Fact]
    public void MountTableParsesOptionalFieldsEscapesAndRemoteSources()
    {
        var table = MountTable.Parse(string.Join('\n',
            "22 1 0:21 / /proc rw,nosuid shared:13 - proc proc rw",
            "686 829 0:90 / /srv/harness/workspaces/projects/0f8fad5b-d9cb-469f-a165-70867728950e rw,relatime shared:482 master:3 - nfs4 nas.lan:/exports/code rw,vers=4.2,hard",
            "700 829 0:91 / /srv/with\\040space\\134x rw - cifs //files.lan/code rw,vers=3.1.1",
            ""));

        Assert.Equal(3, table.Count);
        Assert.Equal("nfs4", table[1].FileSystemType);
        Assert.Equal("nas.lan:/exports/code", table[1].Source);
        Assert.Equal("/srv/harness/workspaces/projects/0f8fad5b-d9cb-469f-a165-70867728950e", table[1].MountPoint);
        Assert.Equal("/srv/with space\\x", table[2].MountPoint);
        Assert.Equal("rw,vers=3.1.1", table[2].SuperOptions);
        Assert.Throws<FormatException>(() => MountTable.Parse("garbage line without separator"));
        Assert.NotEmpty(MountTable.Read());
    }

    [Fact]
    public void CredentialFilesArePrivateExactAndRemoved()
    {
        File.SetUnixFileMode(_credentials.Directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        var reopened = new CredentialFiles(_credentials.Directory, requireRootOwnedTmpfs: false);
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(reopened.Directory));

        var path = reopened.Write(new SmbCredential("harness", "p,a=ss w0rd", "WORKGROUP"));
        Assert.Equal(_credentials.Directory, Path.GetDirectoryName(path));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
        Assert.Equal("username=harness\npassword=p,a=ss w0rd\ndomain=WORKGROUP\n", File.ReadAllText(path));
        CredentialFiles.Remove(path);
        Assert.False(File.Exists(path));

        // A helper killed during a mount leaves its file; the next one starts without it.
        reopened.Write(new SmbCredential("harness", "p,a=ss w0rd"));
        _ = new CredentialFiles(_credentials.Directory, requireRootOwnedTmpfs: false);
        Assert.Empty(Directory.EnumerateFileSystemEntries(_credentials.Directory));

        var link = Path.Combine(_root, "credential-link");
        Directory.CreateSymbolicLink(link, _credentials.Directory);
        Assert.Throws<InvalidOperationException>(() => new CredentialFiles(link, requireRootOwnedTmpfs: false));
        // Production additionally requires a root-owned tmpfs; this unprivileged test user is not root.
        Assert.Throws<InvalidOperationException>(() => new CredentialFiles(_credentials.Directory, requireRootOwnedTmpfs: true));
    }

    [Fact]
    public async Task NfsMountRunsTheMountHelperWithExactArgvGuardsTheMountPointAndIsIdempotent()
    {
        var manager = Manager();
        var status = await manager.MountAsync(_owner, _project, NfsRequest(), TestContext.Current.CancellationToken);

        Assert.True(status.Mounted);
        Assert.True(status.Responsive);
        Assert.Equal("nfs4", status.FileSystemType);
        // Mounted by the address the helper resolved and checked, never by the name (DNS cannot swap it).
        Assert.Equal("192.168.10.5:/exports/code", status.Source);
        var mount = Assert.Single(_mounts.Calls, call => call[0] == "/fake/mount.nfs");
        Assert.Equal(["/fake/mount.nfs", "192.168.10.5:/exports/code", Target, "-n", "-o",
            "vers=4.2,hard,proto=tcp,timeo=100,retrans=3,retry=0,nosuid,nodev"], mount);
        Assert.Equal(["/fake/stat", "--file-system", "--format=%t", "--", Target], _mounts.Calls[^1]);
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserExecute, File.GetUnixFileMode(Target));

        var again = await manager.MountAsync(_owner, _project, NfsRequest(), TestContext.Current.CancellationToken);
        Assert.True(again.Mounted);
        Assert.Single(_mounts.Calls, call => call[0] == "/fake/mount.nfs");

        var conflict = await Assert.ThrowsAsync<StorageOperationException>(() =>
            manager.MountAsync(_owner, _project, NfsRequest("/exports/other"), TestContext.Current.CancellationToken));
        Assert.Equal(StorageHelperProtocol.MountConflict, conflict.Code);
        Assert.Equal(409, conflict.Status);
        Assert.Single(_mounts.Calls, call => call[0] == "/fake/mount.nfs");

        var listed = Assert.Single(manager.List().Mounts);
        Assert.Equal(_owner, listed.OwnerId);
        Assert.Equal(_project, listed.Mount.ProjectId);
        Assert.Null(listed.Mount.Responsive);
    }

    [Theory]
    [InlineData("nfs", "dual.lan", "192.168.10.7:/exports/code")]
    [InlineData("nfs", "v6only.lan", "[fd12::6]:/exports/code")]
    [InlineData("smb", "files.lan", "//192.168.10.6/code")]
    [InlineData("smb", "dual.lan", "//192.168.10.7/code")]
    public async Task HostnamesAreResolvedOnceCheckedAndMountedByTheChosenAddress(string kind, string server, string source)
    {
        var request = kind == "nfs"
            ? new StorageMountRequest(new("nfs", server, Export: "/exports/code"), null)
            : new StorageMountRequest(new("smb", server, Share: "code"), new SmbCredential("harness", "secret"));
        var status = await Manager().MountAsync(_owner, _project, request, TestContext.Current.CancellationToken);
        Assert.Equal(source, status.Source);
        Assert.Equal(source, Assert.Single(_mounts.Calls, call => call[0].StartsWith("/fake/mount.", StringComparison.Ordinal))[1]);
    }

    [Theory]
    [InlineData("nfs", "mixed.lan", "127.0.0.1")]
    [InlineData("nfs", "cluster.lan", "10.96.0.0/12")]
    [InlineData("nfs", "unknown.lan", "does not resolve")]
    [InlineData("nfs", "127.0.0.1", "loopback")]
    [InlineData("smb", "v6only.lan", "no IPv4 address")]
    public async Task RefusedAddressesAreNeverMounted(string kind, string server, string reason)
    {
        var request = kind == "nfs"
            ? new StorageMountRequest(new("nfs", server, Export: "/exports/code"), null)
            : new StorageMountRequest(new("smb", server, Share: "code"), new SmbCredential("harness", "secret"));
        var refused = await Assert.ThrowsAsync<RemoteStorageValidationException>(() =>
            Manager().MountAsync(_owner, _project, request, TestContext.Current.CancellationToken));
        Assert.Equal("server", refused.Field);
        Assert.Contains(reason, refused.Message);
        Assert.DoesNotContain(_mounts.Calls, call => call[0].StartsWith("/fake/mount.", StringComparison.Ordinal));
        Assert.False(Directory.Exists(Target), "A refused request must not prepare a mount point.");
    }

    [Fact]
    public async Task NodeAddressesAreRefusedWhetherDerivedFromInterfacesOrConfigured()
    {
        // A share server literal that this node's own interfaces expose is refused.
        var derived = Options with
        {
            LocalAddresses = () => new HashSet<System.Net.IPAddress> { System.Net.IPAddress.Parse("192.168.10.9") }
        };
        var request = new StorageMountRequest(new("nfs", "192.168.10.9", Export: "/exports/code"), null);
        var refused = await Assert.ThrowsAsync<RemoteStorageValidationException>(() =>
            Manager(derived).MountAsync(_owner, _project, request, TestContext.Current.CancellationToken));
        Assert.Equal("server", refused.Field);
        Assert.Contains("belongs to a cluster node", refused.Message);
        Assert.DoesNotContain(_mounts.Calls, call => call[0] == "/fake/mount.nfs");

        // A configured peer-node address is refused even when it is not a local interface.
        var configured = Options with
        {
            LocalAddresses = () => new HashSet<System.Net.IPAddress>(),
            ConfiguredNodeAddresses = RemoteStorageAddressPolicy.ParseAddresses("192.168.10.9", "test")
        };
        Assert.Contains("belongs to a cluster node", (await Assert.ThrowsAsync<RemoteStorageValidationException>(() =>
            Manager(configured).MountAsync(_owner, _project, request, TestContext.Current.CancellationToken))).Message);

        // Without this node's addresses nothing can be checked against them: the mount is refused,
        // even for a share that names no node, and nothing is mounted.
        var flaky = Options with
        {
            LocalAddresses = () => throw new System.Net.NetworkInformation.NetworkInformationException(),
            ConfiguredNodeAddresses = RemoteStorageAddressPolicy.ParseAddresses("192.168.10.9", "test")
        };
        foreach (var share in new[] { request, NfsRequest() })
        {
            var unreadable = await Assert.ThrowsAsync<StorageOperationException>(() =>
                Manager(flaky).MountAsync(_owner, _project, share, TestContext.Current.CancellationToken));
            Assert.Equal(StorageHelperProtocol.MountFailed, unreadable.Code);
            Assert.Contains("network addresses could not be read", unreadable.Message);
        }
        Assert.DoesNotContain(_mounts.Calls, call => call[0] == "/fake/mount.nfs");
    }

    [Fact]
    public async Task AConfiguredDenyListIsAuthoritativeAndAMountMadeByNameIsStillRecognised()
    {
        var denyLan = Options with { DeniedNetworks = RemoteStorageAddressPolicy.ParseNetworks("192.168.10.0/24", "test") };
        var refused = await Assert.ThrowsAsync<RemoteStorageValidationException>(() =>
            Manager(denyLan).MountAsync(_owner, _project, NfsRequest(), TestContext.Current.CancellationToken));
        Assert.Contains("192.168.10.0/24", refused.Message);

        // A share mounted by name before addresses were pinned is the same mount, not a conflict.
        _mounts.AddAt(Target, "nfs4", "nas.lan:/exports/code");
        var status = await Manager().MountAsync(_owner, _project, NfsRequest(), TestContext.Current.CancellationToken);
        Assert.True(status.Mounted);
        Assert.DoesNotContain(_mounts.Calls, call => call[0] == "/fake/mount.nfs");
    }

    // Found in staging: a purge left the owner's root-owned directories forever, and with them the whole tree (AC66).
    [Fact]
    public void RetiringAnOwnerRemovesOnlyTheEmptySkeletonAndNeverAFile()
    {
        var owner = Path.Combine(Options.UsersDirectory, _owner.ToString("D"));
        var projects = Path.Combine(owner, "projects");
        var sentinel = Path.Combine(projects, _project.ToString("D"));
        WorkspaceLayout.OpenOwnerProjects(Options, _owner).Dispose();
        Directory.CreateDirectory(sentinel);
        var file = Path.Combine(owner, "still-here");
        File.WriteAllText(file, "x");

        // A share mounted beneath the owner stops it before anything changes.
        _mounts.AddAt(sentinel, "nfs4", "nas.lan:/exports/code");
        Assert.Equal(StorageHelperProtocol.MountConflict, Assert.Throws<StorageOperationException>(() => Manager().RetireOwner(_owner)).Code);
        Assert.True(Directory.Exists(sentinel));
        _mounts.RemoveAt(sentinel);

        // So does content: rmdir is the only operation, whoever owns what remains.
        Assert.Equal(StorageHelperProtocol.MountConflict, Assert.Throws<StorageOperationException>(() => Manager().RetireOwner(_owner)).Code);
        Assert.True(File.Exists(file));

        // The empty parts went, so a retry has only the rest to do.
        Assert.False(Directory.Exists(projects));
        File.Delete(file);
        Assert.Equal(new StorageOwnerRetirement(_owner, 0), Manager().RetireOwner(_owner));
        Assert.False(Directory.Exists(owner));
        // Safe to repeat, and an unrelated owner's directory is not its concern.
        Assert.Equal(new StorageOwnerRetirement(_owner, 0), Manager().RetireOwner(_owner));
    }

    [Fact]
    public void RetiringAnOwnerRefusesAnUnmountedStoreAndALink()
    {
        var owner = Path.Combine(Options.UsersDirectory, _owner.ToString("D"));
        var marker = Path.Combine(Options.WorkspaceRoot, StoreLayout.BackingMarkerName);
        File.Delete(marker);
        Assert.Equal(StorageHelperProtocol.WorkspaceUnsafe, Assert.Throws<StorageOperationException>(() => Manager().RetireOwner(_owner)).Code);
        Assert.True(Directory.Exists(owner));
        File.WriteAllText(marker, "");

        // A link standing in for the owner's directory is not followed.
        var elsewhere = Directory.CreateDirectory(Path.Combine(_root, "elsewhere")).FullName;
        Directory.Delete(owner);
        File.CreateSymbolicLink(owner, elsewhere);
        Assert.Equal(StorageHelperProtocol.WorkspaceUnsafe, Assert.Throws<StorageOperationException>(() => Manager().RetireOwner(_owner)).Code);
        Assert.True(Directory.Exists(elsewhere));
        File.Delete(owner);
        Directory.CreateDirectory(owner);
    }

    [Fact]
    public async Task SmbCredentialFileExistsOnlyForTheMountAttemptWhateverItsOutcome()
    {
        var seen = new List<string>();
        _mounts.OnCifs = (call, options) =>
        {
            var file = options.Split(',').Single(option => option.StartsWith("credentials=", StringComparison.Ordinal))["credentials=".Length..];
            Assert.Equal(_credentials.Directory, Path.GetDirectoryName(file));
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(file));
            Assert.Equal("username=harness\npassword=p,a=ss w0rd\n", File.ReadAllText(file));
            Assert.DoesNotContain(call, argument => argument.Contains("w0rd", StringComparison.Ordinal));
            seen.Add(file);
            return seen.Count switch
            {
                1 => FakeMounts.Ok(),
                2 => new(32, false, true, "", "mount error(13): Permission denied", 5),
                _ => new(null, true, true, "", "", 30_000)
            };
        };
        var manager = Manager();
        Assert.True((await manager.MountAsync(_owner, _project, SmbRequest(), TestContext.Current.CancellationToken)).Mounted);
        await manager.UnmountAsync(_owner, _project, force: false, removeMountPoint: false, TestContext.Current.CancellationToken);

        var failed = await Assert.ThrowsAsync<StorageOperationException>(() =>
            manager.MountAsync(_owner, _project, SmbRequest(), TestContext.Current.CancellationToken));
        Assert.Equal(StorageHelperProtocol.MountFailed, failed.Code);
        Assert.Contains("Permission denied", failed.Message, StringComparison.Ordinal);
        var timedOut = await Assert.ThrowsAsync<StorageOperationException>(() =>
            manager.MountAsync(_owner, _project, SmbRequest(), TestContext.Current.CancellationToken));
        Assert.Equal(StorageHelperProtocol.OperationTimeout, timedOut.Code);
        Assert.Equal(504, timedOut.Status);

        _mounts.OnCifs = (_, options) =>
        {
            seen.Add(options.Split(',').Single(option => option.StartsWith("credentials=", StringComparison.Ordinal))["credentials=".Length..]);
            throw new OperationCanceledException();
        };
        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            manager.MountAsync(_owner, _project, SmbRequest(), TestContext.Current.CancellationToken));
        // A credential that could add lines to the file is refused before any file is written.
        var injected = await Assert.ThrowsAsync<RemoteStorageValidationException>(() => manager.MountAsync(_owner, _project,
            SmbRequest() with { Credential = new("harness", "two\nlines") }, TestContext.Current.CancellationToken));
        Assert.Equal("credential.password", injected.Field);

        Assert.Equal(4, seen.Distinct().Count());
        Assert.All(seen, file => Assert.False(File.Exists(file)));
        Assert.Empty(Directory.EnumerateFileSystemEntries(_credentials.Directory));
    }

    [Fact]
    public async Task MountRefusesToHideLocalContentOrReplaceANonDirectory()
    {
        Directory.CreateDirectory(Target);
        File.WriteAllText(Path.Combine(Target, "local.txt"), "local history");
        var manager = Manager();
        var hidden = await Assert.ThrowsAsync<StorageOperationException>(() =>
            manager.MountAsync(_owner, _project, NfsRequest(), TestContext.Current.CancellationToken));
        Assert.Equal(StorageHelperProtocol.MountConflict, hidden.Code);

        var other = Guid.NewGuid();
        File.WriteAllText(Options.Target(_owner, other), "");
        var file = await Assert.ThrowsAsync<StorageOperationException>(() =>
            manager.MountAsync(_owner, other, NfsRequest(), TestContext.Current.CancellationToken));
        Assert.Equal(StorageHelperProtocol.MountConflict, file.Code);
        var linked = Guid.NewGuid();
        var elsewhere = Directory.CreateDirectory(Path.Combine(_root, "elsewhere")).FullName;
        var elsewhereMode = File.GetUnixFileMode(elsewhere);
        Directory.CreateSymbolicLink(Options.Target(_owner, linked), elsewhere);
        var link = await Assert.ThrowsAsync<StorageOperationException>(() =>
            manager.MountAsync(_owner, linked, NfsRequest(), TestContext.Current.CancellationToken));
        Assert.Equal(StorageHelperProtocol.MountConflict, link.Code);
        Assert.Equal(elsewhereMode, File.GetUnixFileMode(elsewhere)); // Nothing is changed through a link.
        Assert.DoesNotContain(_mounts.Calls, call => call[0] == "/fake/mount.nfs");
        await Assert.ThrowsAsync<RemoteStorageValidationException>(() =>
            manager.MountAsync(_owner, _project, new(new("nfs", "nas.lan,soft", Export: "/x"), null), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task StartSecuresTheLayoutAndMountsAndUnmountsRefuseOneThatLostIt()
    {
        Assert.Equal(SharedMode, File.GetUnixFileMode(Options.WorkspaceRoot));
        Assert.Equal(SharedMode, File.GetUnixFileMode(Options.UsersDirectory));
        var manager = Manager();

        // For example a server init step from an older manifest handing users back to uid 1654.
        File.SetUnixFileMode(Options.UsersDirectory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var mount = await Assert.ThrowsAsync<StorageOperationException>(() =>
            manager.MountAsync(_owner, _project, NfsRequest(), TestContext.Current.CancellationToken));
        Assert.Equal(StorageHelperProtocol.WorkspaceUnsafe, mount.Code);
        Assert.Equal(503, mount.Status);
        var unmount = await Assert.ThrowsAsync<StorageOperationException>(() =>
            manager.UnmountAsync(_owner, _project, force: true, removeMountPoint: true, TestContext.Current.CancellationToken));
        Assert.Equal(StorageHelperProtocol.WorkspaceUnsafe, unmount.Code);
        Assert.Empty(_mounts.Calls);
        Assert.False(Directory.Exists(Target));

        WorkspaceLayout.Secure(Options);
        Assert.True((await manager.MountAsync(_owner, _project, NfsRequest(), TestContext.Current.CancellationToken)).Mounted);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancellationRollsBackAFreshMount(bool duringProbe)
    {
        using var cancelled = new CancellationTokenSource();
        ChildProcessResult Cancel()
        {
            cancelled.Cancel();
            throw new OperationCanceledException(cancelled.Token);
        }

        if (duringProbe) _mounts.OnStat = Cancel;
        else _mounts.OnNfs = call =>
        {
            _mounts.AddAt(call[2], "nfs4", call[1]);
            return Cancel();
        };

        var manager = Manager();
        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            manager.MountAsync(_owner, _project, NfsRequest(), cancelled.Token));
        Assert.Empty(_mounts.Read());
        Assert.Contains(_mounts.Calls, call => call.SequenceEqual(new[] { "/fake/umount", "-i", "-c", "-f", "-l", Target }));
    }

    [Fact]
    public async Task ABlockedForceDetachPreventsFurtherUnmountChildren()
    {
        var token = TestContext.Current.CancellationToken;
        var manager = Manager();
        await manager.MountAsync(_owner, _project, NfsRequest(), token);
        var mounted = Assert.Single(_mounts.Read());
        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _mounts.OnUmount = () =>
        {
            _mounts.AddAt(Target, mounted.FileSystemType, mounted.Source);
            return new(null, true, false, "", "", 1, pending.Task);
        };

        var failed = await Assert.ThrowsAsync<StorageOperationException>(() =>
            manager.UnmountAsync(_owner, _project, force: true, removeMountPoint: false, token));
        Assert.Equal(StorageHelperProtocol.UnmountFailed, failed.Code);
        var calls = _mounts.Calls.Count;
        var blocked = await Assert.ThrowsAsync<StorageOperationException>(() =>
            manager.UnmountAsync(_owner, _project, force: false, removeMountPoint: false, token));
        Assert.Equal(StorageHelperProtocol.OperationBlocked, blocked.Code);
        Assert.Equal(calls, _mounts.Calls.Count);

        pending.SetResult();
        _mounts.OnUmount = null;
        Assert.True((await manager.UnmountAsync(_owner, _project, force: true, removeMountPoint: false, token)).WasMounted);
        Assert.Empty(_mounts.Read());
    }

    [Fact]
    public void StartRefusesALinkedUsersDirectory()
    {
        var root = Directory.CreateDirectory(Path.Combine(_root, "linked-workspaces")).FullName;
        Directory.CreateSymbolicLink(Path.Combine(root, "users"), Directory.CreateDirectory(Path.Combine(_root, "target")).FullName);
        var refused = Assert.Throws<StorageOperationException>(() => WorkspaceLayout.Secure(Options with { WorkspaceRoot = root }));
        Assert.Equal(StorageHelperProtocol.WorkspaceUnsafe, refused.Code);
        Assert.Throws<InvalidOperationException>(() =>
            WorkspaceLayout.Secure(Options with { WorkspaceRoot = Path.Combine(_root, "linked-root") })); // Missing root.
    }

    // AC85: the helper verifies each owner's chain per operation, and an absent store grows no tree.
    [Fact]
    public async Task AnOwnersChainIsVerifiedPerOperationAndNothingIsCreatedAboveProjects()
    {
        var manager = Manager();
        var ownerRoot = Path.Combine(Options.UsersDirectory, _owner.ToString("D"));
        Assert.False(Directory.Exists(OwnerProjects));
        Assert.True((await manager.MountAsync(_owner, _project, NfsRequest(), TestContext.Current.CancellationToken)).Mounted);
        Assert.Equal(SharedMode, File.GetUnixFileMode(ownerRoot));
        Assert.Equal(SharedMode, File.GetUnixFileMode(OwnerProjects));

        // An owner the server has not created has no tree, and the helper does not make one.
        var stranger = Guid.NewGuid();
        var missing = await Assert.ThrowsAsync<StorageOperationException>(() =>
            manager.MountAsync(stranger, Guid.NewGuid(), NfsRequest(), TestContext.Current.CancellationToken));
        Assert.Equal(StorageHelperProtocol.WorkspaceUnsafe, missing.Code);
        Assert.False(Directory.Exists(Path.Combine(Options.UsersDirectory, stranger.ToString("D"))));

        // No marker means the store is not mounted here: refused, and nothing appears on the wrong disk.
        var second = Guid.NewGuid();
        Directory.CreateDirectory(Path.Combine(Options.UsersDirectory, second.ToString("D")));
        File.Delete(Path.Combine(Options.WorkspaceRoot, StoreLayout.BackingMarkerName));
        var absent = await Assert.ThrowsAsync<StorageOperationException>(() =>
            manager.MountAsync(second, Guid.NewGuid(), NfsRequest(), TestContext.Current.CancellationToken));
        Assert.Equal(StorageHelperProtocol.WorkspaceUnsafe, absent.Code);
        Assert.False(Directory.Exists(Path.Combine(Options.UsersDirectory, second.ToString("D"), "projects")));
    }

    // AC85: a mount lands only in the requesting owner's tree, and the listing names whose it is.
    [Fact]
    public async Task MountsArePerOwnerAndListedByOwner()
    {
        var manager = Manager();
        var other = Guid.NewGuid();
        Directory.CreateDirectory(Path.Combine(Options.UsersDirectory, other.ToString("D")));
        await manager.MountAsync(_owner, _project, NfsRequest(), TestContext.Current.CancellationToken);
        await manager.MountAsync(other, _project, NfsRequest(), TestContext.Current.CancellationToken);
        Assert.NotEqual(Options.Target(_owner, _project), Options.Target(other, _project));
        Assert.Equal(new[] { _owner, other }.Order(), manager.List().Mounts.Select(mount => mount.OwnerId).Order());
        Assert.False((await manager.StatusAsync(Guid.NewGuid(), _project, probe: false, TestContext.Current.CancellationToken)).Mounted);

        // The old single-level shape is not a project mount.
        _mounts.AddAt(Path.Combine(Options.WorkspaceRoot, "projects", Guid.NewGuid().ToString("D")), "nfs4", "nas:/old");
        Assert.Equal(2, manager.List().Mounts.Count);
    }

    [Fact]
    public async Task AnEmptyMountPointTheHelperDidNotPrepareIsReplacedNotAdopted()
    {
        // Created by the workspace user (here: another mode), which could otherwise rename it away
        // between the helper's check and the mount and leave a symbolic link in its place.
        Directory.CreateDirectory(Target);
        File.SetUnixFileMode(Target, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        // An open descriptor keeps the planted directory's inode (and number) alive after removal.
        using var planted = Native.OpenDirectory(null, Target);
        var manager = Manager();
        await manager.MountAsync(_owner, _project, NfsRequest(), TestContext.Current.CancellationToken);
        var prepared = Native.TryGetMetadata(Target)!.Value;
        Assert.Equal(0u, Native.GetMetadata(planted).LinkCount);
        Assert.False(Native.GetMetadata(planted).SameObject(prepared));
        Assert.Equal((uint)Options.GuardMode, prepared.Permissions);

        // The helper's own unmounted mount point is reused.
        await manager.UnmountAsync(_owner, _project, force: false, removeMountPoint: false, TestContext.Current.CancellationToken);
        await manager.MountAsync(_owner, _project, NfsRequest(), TestContext.Current.CancellationToken);
        Assert.True(prepared.SameObject(Native.TryGetMetadata(Target)!.Value));
    }

    [Fact]
    public async Task AFailedCredentialRemovalAfterAMountDetachesTheShareAndFails()
    {
        var directoryMode = File.GetUnixFileMode(_credentials.Directory);
        _mounts.OnCifs = (_, _) =>
        {
            File.SetUnixFileMode(_credentials.Directory, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            return FakeMounts.Ok();
        };
        try
        {
            var failed = await Assert.ThrowsAsync<StorageOperationException>(() =>
                Manager().MountAsync(_owner, _project, SmbRequest(), TestContext.Current.CancellationToken));
            Assert.Equal(StorageHelperProtocol.MountFailed, failed.Code);
            Assert.Contains("credential file could not be removed", failed.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("w0rd", failed.Message, StringComparison.Ordinal);
            Assert.Empty(_mounts.Read());
            Assert.Equal(["/fake/umount", "-i", "-c", "-f", "-l", Target], _mounts.Calls[^1]);
        }
        finally
        {
            File.SetUnixFileMode(_credentials.Directory, directoryMode);
            foreach (var file in Directory.EnumerateFiles(_credentials.Directory)) File.Delete(file);
        }
    }

    [Fact]
    public async Task EveryLingeringChildKeepsTheProjectFencedUntilAllExit()
    {
        var manager = Manager();
        await manager.MountAsync(_owner, _project, NfsRequest(), TestContext.Current.CancellationToken);
        var probe = new TaskCompletionSource();
        var detach = new TaskCompletionSource();
        _mounts.OnStat = () => new(null, true, false, "", "", 5_000, probe.Task);
        await manager.StatusAsync(_owner, _project, probe: true, TestContext.Current.CancellationToken);
        // Unmounts are allowed while fenced (they are what releases a stalled share).
        _mounts.OnUmount = () => new(null, true, false, "", "", 10_000, detach.Task);
        await manager.UnmountAsync(_owner, _project, force: true, removeMountPoint: false, TestContext.Current.CancellationToken);
        _mounts.OnStat = null;
        _mounts.OnUmount = null;

        detach.SetResult();
        Assert.Equal(StorageHelperProtocol.OperationBlocked, (await Assert.ThrowsAsync<StorageOperationException>(() =>
            manager.MountAsync(_owner, _project, NfsRequest(), TestContext.Current.CancellationToken))).Code);
        probe.SetResult();
        Assert.True((await manager.MountAsync(_owner, _project, NfsRequest(), TestContext.Current.CancellationToken)).Mounted);
    }

    [Fact]
    public async Task SuccessfulExitWithoutTheExpectedMountIsAFailure()
    {
        _mounts.OnNfs = _ => FakeMounts.Ok(); // Exit 0 but nothing appears in the mount table.
        var failure = await Assert.ThrowsAsync<StorageOperationException>(() =>
            Manager().MountAsync(_owner, _project, NfsRequest(), TestContext.Current.CancellationToken));
        Assert.Equal(StorageHelperProtocol.MountFailed, failure.Code);
    }

    [Fact]
    public async Task UnmountTriesNormallyThenForceDetachesAndCanRemoveTheMountPoint()
    {
        var manager = Manager();
        await manager.MountAsync(_owner, _project, NfsRequest(), TestContext.Current.CancellationToken);
        _mounts.Busy = true;
        var result = await manager.UnmountAsync(_owner, _project, force: false, removeMountPoint: true, TestContext.Current.CancellationToken);

        Assert.True(result.WasMounted);
        Assert.True(result.Forced);
        Assert.True(result.MountPointRemoved);
        Assert.False(Directory.Exists(Target));
        Assert.Equal(["/fake/umount", "-i", "-c", Target], _mounts.Calls[^2]);
        Assert.Equal(["/fake/umount", "-i", "-c", "-f", "-l", Target], _mounts.Calls[^1]);

        _mounts.Busy = false;
        await manager.MountAsync(_owner, _project, NfsRequest(), TestContext.Current.CancellationToken);
        var normal = await manager.UnmountAsync(_owner, _project, force: false, removeMountPoint: false, TestContext.Current.CancellationToken);
        Assert.False(normal.Forced);
        Assert.True(Directory.Exists(Target));

        await manager.MountAsync(_owner, _project, NfsRequest(), TestContext.Current.CancellationToken);
        var forced = await manager.UnmountAsync(_owner, _project, force: true, removeMountPoint: false, TestContext.Current.CancellationToken);
        Assert.True(forced.Forced);
        Assert.Equal(["/fake/umount", "-i", "-c", "-f", "-l", Target], _mounts.Calls[^1]);

        var absent = await manager.UnmountAsync(_owner, Guid.NewGuid(), force: false, removeMountPoint: true, TestContext.Current.CancellationToken);
        Assert.False(absent.WasMounted);
        Assert.False(absent.MountPointRemoved);
    }

    [Fact]
    public async Task AChildThatSurvivesSigkillFencesTheProjectUntilItExits()
    {
        var manager = Manager();
        await manager.MountAsync(_owner, _project, NfsRequest(), TestContext.Current.CancellationToken);
        var release = new TaskCompletionSource();
        _mounts.OnStat = () => new(null, true, false, "", "", 5_000, release.Task);

        var stalled = await manager.StatusAsync(_owner, _project, probe: true, TestContext.Current.CancellationToken);
        Assert.False(stalled.Responsive);
        var blocked = await manager.StatusAsync(_owner, _project, probe: true, TestContext.Current.CancellationToken);
        Assert.False(blocked.Responsive);
        Assert.Contains("blocked in the kernel", blocked.Detail, StringComparison.Ordinal);
        var refused = await Assert.ThrowsAsync<StorageOperationException>(() =>
            manager.CompatibilityAsync(_owner, _project, TestContext.Current.CancellationToken));
        Assert.Equal(StorageHelperProtocol.OperationBlocked, refused.Code);
        Assert.Equal(503, refused.Status);
        var stats = _mounts.Calls.Count(call => call[0] == "/fake/stat");

        release.SetResult();
        _mounts.OnStat = null;
        Assert.True((await manager.StatusAsync(_owner, _project, probe: true, TestContext.Current.CancellationToken)).Responsive);
        Assert.Equal(stats + 1, _mounts.Calls.Count(call => call[0] == "/fake/stat"));
    }

    [Fact]
    public async Task CompatibilityRunsTheProbeAsTheWorkspaceUserWithoutPrivileges()
    {
        var manager = Manager();
        var notMounted = await Assert.ThrowsAsync<StorageOperationException>(() =>
            manager.CompatibilityAsync(_owner, _project, TestContext.Current.CancellationToken));
        Assert.Equal(StorageHelperProtocol.NotMounted, notMounted.Code);

        await manager.MountAsync(_owner, _project, NfsRequest(), TestContext.Current.CancellationToken);
        var report = await manager.CompatibilityAsync(_owner, _project, TestContext.Current.CancellationToken);

        Assert.True(report.Supported);
        Assert.Equal("true", report.GitConfig["core.symlinks"]);
        var call = _mounts.Calls[^1];
        Assert.Equal(["/fake/setpriv", "--reuid=1654", "--regid=1654", "--groups=1654", "--inh-caps=-all",
            "--bounding-set=-all", "--no-new-privs", "--"], call.Take(8));
        Assert.Equal([StorageHelperHost.CompatibilityProbeArgument, Target], call.TakeLast(2));
        Assert.EndsWith("Harness.StorageHelper.dll", call[9], StringComparison.Ordinal);
        Assert.Equal("1", _mounts.LastEnvironment!["DOTNET_SYSTEM_IO_DISABLEFILELOCKING"]);

        _mounts.CompatibilityOutput = "not json";
        var unreadable = await Assert.ThrowsAsync<StorageOperationException>(() =>
            manager.CompatibilityAsync(_owner, _project, TestContext.Current.CancellationToken));
        Assert.Equal(StorageHelperProtocol.ProbeFailed, unreadable.Code);
    }

    [Fact]
    public async Task BoundedRunnerKillsTimedOutChildrenAndBoundsTheirOutput()
    {
        var runner = new BoundedChildProcessRunner(TimeSpan.FromSeconds(2), maximumOutputBytes: 1024);
        var started = Stopwatch.StartNew();
        var slept = await runner.RunAsync(new(["/bin/sleep", "30"], TimeSpan.FromMilliseconds(200)), TestContext.Current.CancellationToken);
        Assert.True(slept.TimedOut);
        Assert.True(slept.Exited);
        Assert.False(slept.Succeeded);
        Assert.True(started.Elapsed < TimeSpan.FromSeconds(5), started.Elapsed.ToString());

        var noisy = await runner.RunAsync(new(["/bin/sh", "-c", "head -c 100000 /dev/zero | tr '\\0' x; echo err >&2"],
            TimeSpan.FromSeconds(10)), TestContext.Current.CancellationToken);
        Assert.True(noisy.Succeeded);
        Assert.Equal(1024, noisy.StandardOutput.Length);
        Assert.Equal("err\n", noisy.StandardError);

        var environment = await runner.RunAsync(new(["/usr/bin/env"], TimeSpan.FromSeconds(10),
            new Dictionary<string, string> { ["EXTRA"] = "1" }), TestContext.Current.CancellationToken);
        Assert.Equal(["EXTRA=1", "LC_ALL=C", "PATH=/usr/sbin:/usr/bin:/sbin:/bin"],
            environment.StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries).Order(StringComparer.Ordinal));
        await Assert.ThrowsAsync<ArgumentException>(() => runner.RunAsync(new(["sleep"], TimeSpan.FromSeconds(1)), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task StatusProbeOfAStalledShareReturnsUnresponsiveWithinItsBoundAndKillsTheProbe()
    {
        // Test seam for a stalled filesystem: the probe executable never answers, like statfs on
        // a silent NFS server. The real runner must give up at the probe timeout and kill it.
        var pidFile = Path.Combine(_root, "probe.pid");
        var stalledStat = Path.Combine(_root, "stalled-stat");
        File.WriteAllText(stalledStat, $"#!/bin/sh\necho $$ > '{pidFile}'\nexec sleep 30\n");
        File.SetUnixFileMode(stalledStat, UnixFileMode.UserRead | UnixFileMode.UserExecute | UnixFileMode.UserWrite);
        var options = Options with { StatExecutable = stalledStat };
        options = options with { ProbeTimeout = TimeSpan.FromMilliseconds(500) };
        var realProbe = new ProbeOnlyRunner(new BoundedChildProcessRunner(TimeSpan.FromSeconds(2)), _mounts, stalledStat);
        var manager = new MountManager(options, realProbe, _mounts.Read, _credentials, NullLogger.Instance);
        _mounts.AddAt(Target, "nfs4", "nas.lan:/exports/code");

        var started = Stopwatch.StartNew();
        var status = await manager.StatusAsync(_owner, _project, probe: true, TestContext.Current.CancellationToken);
        started.Stop();

        Assert.True(status.Mounted);
        Assert.False(status.Responsive);
        Assert.Contains("did not answer", status.Detail, StringComparison.Ordinal);
        Assert.True(started.Elapsed < TimeSpan.FromSeconds(3), started.Elapsed.ToString());
        var pid = int.Parse(File.ReadAllText(pidFile).Trim(), System.Globalization.CultureInfo.InvariantCulture);
        Assert.False(Directory.Exists($"/proc/{pid}"), "The stalled probe must have been killed and reaped.");
    }

    [Theory]
    [InlineData("/dev/shm")]
    [InlineData(null)]
    public void CompatibilityProbeOnLocalPosixFilesystemsAllowsEverythingAndCleansUp(string? baseDirectory)
    {
        var root = Path.Combine(baseDirectory ?? AppContext.BaseDirectory, "harness-probe-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var report = GitCompatibilityProbe.Run(root);

            Assert.True(report.Supported, report.RefusalReason);
            Assert.True(GitCompatibilityProbe.Observe(root).NoReplaceRename);
            Assert.True(report.ExclusiveCreate);
            Assert.True(report.AtomicRename);
            Assert.True(report.Symlinks);
            Assert.True(report.FileMode);
            Assert.True(report.CaseSensitive);
            Assert.True(report.HardLinks);
            Assert.Equal(new Dictionary<string, string>
            {
                ["core.symlinks"] = "true",
                ["core.filemode"] = "true",
                ["core.ignorecase"] = "false"
            }, report.GitConfig);
            Assert.Empty(report.Notes);
            Assert.Empty(Directory.EnumerateFileSystemEntries(root));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    // A User's own NFS or SMB server can answer any name with a link, which the kernel resolves in the probe's namespace, where every owner's
    // tree is visible. A link standing at the probe directory's name stands in for that: before, the probe wrote its files through it.
    [Fact]
    public void CompatibilityProbeFollowsNoLinkTheShareAnswers()
    {
        var share = Directory.CreateDirectory(Path.Combine(_root, "share")).FullName;
        var victim = Directory.CreateDirectory(Path.Combine(_root, "another-owner")).FullName;
        File.WriteAllText(Path.Combine(victim, "index"), "theirs");
        const string name = GitCompatibilityProbe.DirectoryPrefix + "planted";
        File.CreateSymbolicLink(Path.Combine(share, name), victim);

        var observed = GitCompatibilityProbe.Observe(share, name);

        Assert.NotNull(observed.SetupFailure);
        Assert.Equal(["index"], Directory.EnumerateFileSystemEntries(victim).Select(Path.GetFileName));
        Assert.Equal("theirs", File.ReadAllText(Path.Combine(victim, "index")));

        // The share root itself is reached through no link either.
        var linkedRoot = Path.Combine(_root, "linked-share");
        File.CreateSymbolicLink(linkedRoot, victim);
        Assert.NotNull(GitCompatibilityProbe.Observe(linkedRoot).SetupFailure);
        Assert.Equal(["index"], Directory.EnumerateFileSystemEntries(victim).Select(Path.GetFileName));
    }

    // Only a share that keeps no executable bit, or refuses chmod, stores no modes; any other failure (EIO, ETIMEDOUT or ESTALE from a
    // share that stopped answering) must fail the probe instead of being persisted as core.filemode=false.
    [Fact]
    public void CompatibilityModeProbeTellsARefusedChmodFromAFailedOne()
    {
        var path = Path.Combine(_root, "mode");
        File.WriteAllText(path, "");
        using (var file = Native.OpenBeneath(null, path, Native.OpenWriteOnly))
            Assert.True(GitCompatibilityProbe.StoresFileMode(file));

        // procfs refuses every mode change with EPERM (fs/proc/base.c, proc_setattr).
        using (var refusing = Native.OpenBeneath(null, $"/proc/{Environment.ProcessId}/status", Native.OpenReadOnly))
            Assert.False(GitCompatibilityProbe.StoresFileMode(refusing));

        // fchmod of an O_PATH descriptor fails with EBADF (open(2)): an error, not an answer about modes.
        const int pathOnly = 0x200000; // O_PATH
        using var failing = Native.OpenBeneath(null, path, pathOnly);
        var failure = Assert.Throws<IOException>(() => GitCompatibilityProbe.StoresFileMode(failing));
        Assert.Contains("(errno 9)", failure.Message, StringComparison.Ordinal);
    }

    // The errnos no local filesystem here returns from fchmod: EACCES (SMB STATUS_ACCESS_DENIED, NFS4ERR_ACCESS) and
    // EOPNOTSUPP (NFS4ERR_ATTRNOTSUPP) answer "no modes"; EIO, ETIMEDOUT, ESTALE and EINVAL are failures.
    [Theory]
    [InlineData(1, true)]
    [InlineData(13, true)]
    [InlineData(95, true)]
    [InlineData(5, false)]
    [InlineData(110, false)]
    [InlineData(116, false)]
    [InlineData(22, false)]
    public void CompatibilityModeProbeMapsOnlyRefusalErrnosToNoModes(int errno, bool refusal) =>
        Assert.Equal(refusal, GitCompatibilityProbe.IsModeRefusal(new IOException("fchmod", errno)));

    [Fact]
    public void CompatibilityProbeRefusesAnUnwritableShare()
    {
        var root = Path.Combine(_root, "read-only-share");
        Directory.CreateDirectory(root);
        File.SetUnixFileMode(root, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            var report = GitCompatibilityProbe.Run(root);
            Assert.False(report.Supported);
            Assert.Contains("cannot create a directory", report.RefusalReason, StringComparison.Ordinal);
            Assert.Empty(report.GitConfig);
        }
        finally { File.SetUnixFileMode(root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); }
    }

    [Fact]
    public void CompatibilityDecisionMapsObservationsToGitConfigOrRefusal()
    {
        var smbLike = GitCompatibilityProbe.Decide(new(null, true, true, true, false, false, true, true, null));
        Assert.True(smbLike.Supported);
        Assert.Equal("true", smbLike.GitConfig["core.symlinks"]);
        Assert.Equal("false", smbLike.GitConfig["core.filemode"]);
        Assert.Equal("true", smbLike.GitConfig["core.ignorecase"]);
        Assert.Equal(2, smbLike.Notes.Count);

        var noLinks = GitCompatibilityProbe.Decide(new(null, true, true, false, true, true, false, true, "left a directory"));
        Assert.Equal("false", noLinks.GitConfig["core.symlinks"]);
        Assert.Contains(noLinks.Notes, note => note.Contains("pnpm", StringComparison.Ordinal));
        Assert.Contains("left a directory", noLinks.Notes);

        var noExclusive = GitCompatibilityProbe.Decide(new(null, false, true, true, true, true, true, true, null));
        Assert.False(noExclusive.Supported);
        Assert.Contains("O_EXCL", noExclusive.RefusalReason, StringComparison.Ordinal);
        Assert.Empty(noExclusive.GitConfig);

        var noRename = GitCompatibilityProbe.Decide(new(null, true, false, true, true, true, true, true, null));
        Assert.False(noRename.Supported);
        Assert.Contains("atomically", noRename.RefusalReason, StringComparison.Ordinal);

        var broken = GitCompatibilityProbe.Decide(new("Basic file operations failed", true, true, true, true, true, true, true, null));
        Assert.Equal("Basic file operations failed", broken.RefusalReason);

        // An NFS share: the client refuses RENAME_NOREPLACE, so Harness creates new files with a hard link.
        var nfs = GitCompatibilityProbe.Decide(new(null, true, true, true, true, true, true, false, null));
        Assert.True(nfs.Supported, nfs.RefusalReason);
        Assert.Empty(nfs.Notes);

        // Without hard links too, every new file would fail with EPERM: the share is refused at creation instead.
        var nfsWithoutLinks = GitCompatibilityProbe.Decide(new(null, true, true, true, true, true, false, false, null));
        Assert.False(nfsWithoutLinks.Supported);
        Assert.Contains("RENAME_NOREPLACE", nfsWithoutLinks.RefusalReason, StringComparison.Ordinal);
        Assert.Contains("hard links", nfsWithoutLinks.RefusalReason, StringComparison.Ordinal);
        Assert.Empty(nfsWithoutLinks.GitConfig);
    }

    [Fact]
    public async Task ClientAndHelperRoundTripOverTheUnixSocketWithTokenRotationAndTypedErrors()
    {
        var socket = Path.Combine(Path.GetTempPath(), $"hsh-{Guid.NewGuid():N}.sock");
        var tokenPath = Path.Combine(_root, "token");
        var token = Convert.ToHexString(Guid.NewGuid().ToByteArray()) + Convert.ToHexString(Guid.NewGuid().ToByteArray());
        File.WriteAllText(tokenPath, "stale-token-value-that-is-long-enough-to-pass\n");
        await using var app = StorageHelperHost.Build(Options, _mounts, _mounts.Read, _credentials, token,
            kestrel => kestrel.ListenUnixSocket(socket));
        await app.StartAsync(TestContext.Current.CancellationToken);
        try
        {
            using var client = new StorageHelperClient(SocketClient(socket), tokenPath);
            var unauthorized = await Assert.ThrowsAsync<StorageHelperException>(() =>
                client.GetStatusAsync(_owner, _project, probe: false, TestContext.Current.CancellationToken));
            Assert.Equal(StorageHelperException.Unavailable, unauthorized.Code);

            // A restarted helper publishes a new token; the client re-reads it after one 401.
            File.WriteAllText(tokenPath, token + "\n");
            Assert.False((await client.GetStatusAsync(_owner, _project, probe: false, TestContext.Current.CancellationToken)).Mounted);

            var mounted = await client.MountAsync(_owner, _project, new("nfs", "nas.lan", Export: "/exports/code"), null,
                TestContext.Current.CancellationToken);
            Assert.True(mounted.Mounted);
            Assert.True(mounted.Responsive);
            var status = await client.GetStatusAsync(_owner, _project, probe: false, TestContext.Current.CancellationToken);
            Assert.True(status.Mounted);
            Assert.Null(status.Responsive);
            Assert.True((await client.CheckGitCompatibilityAsync(_owner, _project, TestContext.Current.CancellationToken)).Supported);

            var invalid = await Assert.ThrowsAsync<RemoteStorageValidationException>(() =>
                client.MountAsync(_owner, Guid.NewGuid(), new("nfs", "nas.lan", Export: "/x", Options: ["soft"]), null, TestContext.Current.CancellationToken));
            Assert.Equal("options", invalid.Field);
            var conflict = await Assert.ThrowsAsync<StorageHelperException>(() =>
                client.MountAsync(_owner, _project, new("nfs", "nas.lan", Export: "/elsewhere"), null, TestContext.Current.CancellationToken));
            Assert.Equal(StorageHelperProtocol.MountConflict, conflict.Code);

            var unmounted = await client.UnmountAsync(_owner, _project, force: false, removeMountPoint: true, TestContext.Current.CancellationToken);
            Assert.True(unmounted.WasMounted);
            Assert.True(unmounted.MountPointRemoved);

            using var raw = SocketClient(socket);
            raw.DefaultRequestHeaders.Authorization = new("Bearer", token);
            using var unknownMember = await raw.PostAsync($"v1/owners/{_owner:D}/mounts/{_project:D}",
                new StringContent("{\"settings\":{\"kind\":\"nfs\",\"server\":\"nas.lan\",\"export\":\"/x\"},\"credential\":null,\"target\":\"/etc\"}",
                    Encoding.UTF8, "application/json"), TestContext.Current.CancellationToken);
            Assert.Equal(400, (int)unknownMember.StatusCode);
            // The helper refuses an oversized request on its headers and closes the connection without reading the
            // body. A client that sends the body at once races that close: under load its write can fail with
            // "Broken pipe" before it reads the 413. Expect: 100-continue makes the order certain (the body is sent
            // only after the helper asked for it, which it never does). The server's own client cannot meet this:
            // its largest request, validated settings and a credential, is far below the bound.
            using var tooLarge = new HttpRequestMessage(HttpMethod.Post, $"v1/owners/{_owner:D}/mounts/{_project:D}")
            {
                Content = new StringContent(new string(' ', StorageHelperProtocol.MaximumRequestBytes + 1), Encoding.UTF8, "application/json")
            };
            tooLarge.Headers.ExpectContinue = true;
            using var oversized = await raw.SendAsync(tooLarge, TestContext.Current.CancellationToken);
            Assert.Equal(413, (int)oversized.StatusCode);
            using var nonCanonical = await raw.GetAsync($"v1/owners/{_owner:D}/mounts/{_project.ToString("D").ToUpperInvariant()}", TestContext.Current.CancellationToken);
            Assert.Equal(400, (int)nonCanonical.StatusCode);
            using var traversal = await raw.GetAsync($"v1/owners/{_owner:D}/mounts/..%2F..%2Fetc", TestContext.Current.CancellationToken);
            Assert.Equal(400, (int)traversal.StatusCode);
            raw.DefaultRequestHeaders.Authorization = new("Bearer", token + "x");
            using var wrong = await raw.GetAsync("v1/health", TestContext.Current.CancellationToken);
            Assert.Equal(401, (int)wrong.StatusCode);
        }
        finally
        {
            await app.StopAsync(TestContext.Current.CancellationToken);
            File.Delete(socket);
        }
    }

    [Fact]
    public async Task ClientReportsAMissingHelperAsUnavailable()
    {
        var tokenPath = Path.Combine(_root, "token");
        using var noToken = new StorageHelperClient(SocketClient(Path.Combine(_root, "absent.sock")), tokenPath);
        Assert.Equal(StorageHelperException.Unavailable, (await Assert.ThrowsAsync<StorageHelperException>(() =>
            noToken.GetStatusAsync(Guid.NewGuid(), Guid.NewGuid(), probe: false, TestContext.Current.CancellationToken))).Code);
        File.WriteAllText(tokenPath, new string('t', 40));
        using var noSocket = new StorageHelperClient(SocketClient(Path.Combine(_root, "absent.sock")), tokenPath);
        Assert.Equal(StorageHelperException.Unavailable, (await Assert.ThrowsAsync<StorageHelperException>(() =>
            noSocket.GetStatusAsync(Guid.NewGuid(), Guid.NewGuid(), probe: false, TestContext.Current.CancellationToken))).Code);
    }

    private static HttpClient SocketClient(string socketPath) => new(UnixSocketHttp.Handler(socketPath))
    { BaseAddress = new Uri("http://harness-storage-helper/") };

    /// <summary>Runs the probe executable for real and everything else through the fakes.</summary>
    private sealed class ProbeOnlyRunner(IChildProcessRunner real, IChildProcessRunner fake, string probe) : IChildProcessRunner
    {
        public Task<ChildProcessResult> RunAsync(ChildProcessSpec spec, CancellationToken cancellationToken) =>
            spec.Arguments[0] == probe ? real.RunAsync(spec, cancellationToken) : fake.RunAsync(spec, cancellationToken);
    }

    /// <summary>Fake mount helpers over an in-memory mount table, recording every argv.</summary>
    private sealed class FakeMounts : IChildProcessRunner
    {
        private readonly ConcurrentDictionary<string, MountEntry> _table = new();
        internal List<string[]> Calls { get; } = [];
        internal IReadOnlyDictionary<string, string>? LastEnvironment;
        internal Func<string[], ChildProcessResult>? OnNfs;
        internal Func<string[], string, ChildProcessResult>? OnCifs;
        internal Func<ChildProcessResult>? OnStat;
        internal Func<ChildProcessResult>? OnUmount;
        internal bool Busy;
        internal string? CompatibilityOutput;

        internal static ChildProcessResult Ok(string output = "") => new(0, false, true, output, "", 3);

        internal IReadOnlyList<MountEntry> Read() => _table.Values.ToArray();

        internal void RemoveAt(string target) => _table.TryRemove(target, out _);

        internal void AddAt(string target, string type, string source) =>
            _table[target] = new(target, type, source, "rw");

        public Task<ChildProcessResult> RunAsync(ChildProcessSpec spec, CancellationToken cancellationToken)
        {
            var call = spec.Arguments.ToArray();
            lock (Calls) Calls.Add(call);
            LastEnvironment = spec.Environment;
            var target = call.Length > 2 ? call[2] : "";
            ChildProcessResult result;
            switch (Path.GetFileName(call[0]))
            {
                case "mount.nfs":
                    result = OnNfs?.Invoke(call) ?? Mounted(target, call[5].Contains("vers=3,", StringComparison.Ordinal) ? "nfs" : "nfs4", call[1]);
                    break;
                case "mount.cifs":
                    result = OnCifs is null ? Mounted(target, "cifs", call[1]) : OnCifs(call, call[5]);
                    if (result.Succeeded && OnCifs is not null) _table[target] = new(target, "cifs", call[1], "rw");
                    break;
                case "umount":
                    var mountPoint = call[^1];
                    if (Busy && !call.Contains("-l")) result = new(32, false, true, "", "umount: target is busy.", 2);
                    else { _table.TryRemove(mountPoint, out _); result = OnUmount?.Invoke() ?? Ok(); }
                    break;
                case "stat":
                    result = OnStat?.Invoke() ?? Ok("6969");
                    break;
                case "setpriv":
                    result = Ok(CompatibilityOutput ?? JsonSerializer.Serialize(
                        GitCompatibilityProbe.Decide(new(null, true, true, true, true, true, true, true, null)), Json));
                    break;
                default:
                    throw new InvalidOperationException($"Unexpected executable {call[0]}");
            }
            return Task.FromResult(result);
        }

        private ChildProcessResult Mounted(string target, string type, string source)
        {
            _table[target] = new(target, type, source, "rw");
            return Ok();
        }
    }
}
