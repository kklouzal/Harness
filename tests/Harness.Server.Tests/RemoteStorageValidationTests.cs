using Harness.Storage;
using Xunit;

namespace Harness.Server.Tests;

public sealed class RemoteStorageValidationTests
{
    private static RemoteStorageSettings Nfs(string server = "nas.lan", string export = "/srv/exports/code",
        string? subdirectory = null, params string[] options) =>
        new("nfs", server, Export: export, Subdirectory: subdirectory, Options: options);

    private static RemoteStorageSettings Smb(string server = "files.lan", string share = "code",
        string? subdirectory = null, params string[] options) =>
        new("smb", server, Share: share, Subdirectory: subdirectory, Options: options);

    private static readonly SmbCredential Credential = new("harness", "p,a=ss w0rd;$(x)");

    private static string FieldOf(Action action) => Assert.Throws<RemoteStorageValidationException>(action).Field;

    [Fact]
    public void NfsDefaultsAreHardTcpWithForcedSafetyOptions()
    {
        var storage = RemoteStorageValidation.Validate(Nfs(), null);

        Assert.Equal(RemoteStorageKind.Nfs, storage.Kind);
        Assert.Equal("nas.lan:/srv/exports/code", storage.Source);
        Assert.Equal("nfs4", storage.FileSystemType);
        Assert.Equal("vers=4.2,hard,proto=tcp,timeo=100,retrans=3,retry=0,nosuid,nodev", storage.OptionString);
        Assert.Null(storage.Credential);
    }

    [Fact]
    public void NfsAllowlistedOptionsAreCanonicalisedAndVersion3KeepsLocksLocal()
    {
        var storage = RemoteStorageValidation.Validate(
            Nfs("10.0.0.5", "/", "team/app", "nconnect=4", "retrans=5", "timeo=600", "proto=tcp", "hard", "vers=3"), null);

        Assert.Equal("10.0.0.5:/team/app", storage.Source);
        Assert.Equal("nfs", storage.FileSystemType);
        Assert.Equal("vers=3,hard,proto=tcp,timeo=600,retrans=5,nconnect=4,retry=0,nolock,nosuid,nodev", storage.OptionString);
        Assert.Equal("nas.lan:/x/sub", RemoteStorageValidation.Validate(Nfs(export: "/x", subdirectory: "sub"), null).Source);
        Assert.Contains("vers=4.1", RemoteStorageValidation.Validate(Nfs(options: "vers=4.1"), null).Options);
    }

    [Fact]
    public void SmbDefaultsFixTheWorkspaceIdentityAndSymlinksAndNeverCarryThePassword()
    {
        var storage = RemoteStorageValidation.Validate(Smb(subdirectory: "projects/app"), Credential);

        Assert.Equal("//files.lan/code/projects/app", storage.Source);
        Assert.Equal("cifs", storage.FileSystemType);
        Assert.Equal("vers=3.1.1,mfsymlinks,uid=1654,gid=1654,file_mode=0770,dir_mode=0770,cache=strict,echo_interval=15,nosuid,nodev,nodfs",
            storage.OptionString);
        Assert.Same(Credential, storage.Credential);
        Assert.DoesNotContain(Credential.Password, storage.OptionString, StringComparison.Ordinal);
        Assert.DoesNotContain(Credential.Password, storage.Identity, StringComparison.Ordinal);
        Assert.DoesNotContain(Credential.Password, storage.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(Credential.Password, Credential.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(Credential.Password, new StorageMountRequest(Smb(), Credential).ToString(), StringComparison.Ordinal);

        var tuned = RemoteStorageValidation.Validate(Smb(options: ["seal", "vers=3.0", "cache=none", "file_mode=0660",
            "dir_mode=0750", "uid=1654", "gid=1654", "mfsymlinks", "echo_interval=5"]), Credential);
        Assert.Equal("vers=3.0,seal,mfsymlinks,uid=1654,gid=1654,file_mode=0660,dir_mode=0750,cache=none,echo_interval=5,nosuid,nodev,nodfs",
            tuned.OptionString);
    }

    [Theory]
    [InlineData("NAS.Example.LAN", "nas.example.lan")]
    [InlineData("192.168.1.250", "192.168.1.250")]
    [InlineData("fd00::12", "fd00::12")]
    [InlineData("[FD00:0:0::12]", "fd00::12")]
    [InlineData("a-1.b", "a-1.b")]
    public void ServersAreNormalised(string server, string expected) =>
        Assert.Equal(expected, RemoteStorageValidation.NormalizeServer(server, out _));

    [Theory]
    [InlineData("")]
    [InlineData("nas.lan:2049")]
    [InlineData("user@nas.lan")]
    [InlineData("nas.lan/export")]
    [InlineData("nas lan")]
    [InlineData("nas.lan,soft")]
    [InlineData("-o")]
    [InlineData("nas-.lan")]
    [InlineData("nas..lan")]
    [InlineData("nas.lan.")]
    [InlineData("10.1")]
    [InlineData("010.0.0.1")]
    [InlineData("256.1.1.1")]
    [InlineData("1.2.3.4.5")]
    [InlineData("0.0.0.0")]
    [InlineData("255.255.255.255")]
    [InlineData("224.0.0.1")]
    [InlineData("12345")]
    [InlineData("0xc0a80105")]
    [InlineData("192.168.1.0x5")]
    [InlineData("::")]
    [InlineData("ff02::1")]
    [InlineData("fe80::1%eth0")]
    [InlineData("[fd00::1")]
    [InlineData("nas.lan\n")]
    [InlineData("nаs.lan")]
    public void InvalidServersAreRefused(string server) =>
        Assert.Equal("server", FieldOf(() => RemoteStorageValidation.Validate(Nfs(server: server), null)));

    [Theory]
    [InlineData("127.0.0.1", "loopback")]
    [InlineData("127.8.9.10", "loopback")]
    [InlineData("::1", "loopback")]
    [InlineData("::ffff:127.0.0.1", "loopback")]
    [InlineData("169.254.169.254", "link-local")]
    [InlineData("fe80::1", "link-local")]
    [InlineData("0.0.0.0", "unspecified")]
    [InlineData("0.1.2.3", "unspecified")]
    [InlineData("::", "unspecified")]
    [InlineData("224.0.0.1", "multicast")]
    [InlineData("ff02::1", "multicast")]
    [InlineData("255.255.255.255", "broadcast")]
    [InlineData("172.16.64.10", "172.16.64.0/18")]
    [InlineData("172.16.127.255", "172.16.64.0/18")]
    [InlineData("10.96.0.1", "10.96.0.0/12")]
    [InlineData("10.111.255.1", "10.96.0.0/12")]
    public void NodeLocalAndClusterAddressesAreRefusedWithTheirReason(string server, string reason)
    {
        var refused = Assert.Throws<RemoteStorageValidationException>(() => RemoteStorageValidation.Validate(Nfs(server: server), null));
        Assert.Equal("server", refused.Field);
        Assert.Contains(reason, refused.Message);
    }

    [Theory]
    [InlineData("192.168.1.10")]
    [InlineData("10.0.0.5")]
    [InlineData("172.16.8.20")]
    [InlineData("172.16.128.1")]
    [InlineData("10.95.255.255")]
    [InlineData("fd12::5")]
    [InlineData("nas.lan")]
    public void LanAddressesAndHostnamesPassTheSharedCheck(string server) =>
        Assert.Equal("nfs4", RemoteStorageValidation.Validate(Nfs(server: server), null).FileSystemType);

    [Fact]
    public void TheDeniedNetworksAreConfigurable()
    {
        var custom = RemoteStorageAddressPolicy.ParseNetworks("192.168.10.0/24, 10.200.0.0/16", "test");
        Assert.Equal(["192.168.10.0/24", "10.200.0.0/16"], custom.Select(network => network.ToString()));
        Assert.Equal("server", FieldOf(() => RemoteStorageValidation.Validate(Nfs(server: "192.168.10.9"), null, custom)));
        // The default cluster ranges no longer apply, the fixed refusals still do.
        Assert.Equal("nfs4", RemoteStorageValidation.Validate(Nfs(server: "10.96.0.1"), null, custom).FileSystemType);
        Assert.Equal("server", FieldOf(() => RemoteStorageValidation.Validate(Nfs(server: "127.0.0.1"), null, [])));

        Assert.Same(RemoteStorageAddressPolicy.DefaultDeniedNetworks, RemoteStorageAddressPolicy.ParseNetworks(null, "test"));
        Assert.Same(RemoteStorageAddressPolicy.DefaultDeniedNetworks, RemoteStorageAddressPolicy.ParseNetworks("  ", "test"));
        Assert.Empty(RemoteStorageAddressPolicy.ParseNetworks("none", "test"));
        Assert.Throws<InvalidOperationException>(() => RemoteStorageAddressPolicy.ParseNetworks("10.96.0.1/12", "test"));
        Assert.Throws<InvalidOperationException>(() => RemoteStorageAddressPolicy.ParseNetworks("not-a-network", "test"));
    }

    [Fact]
    public void NodeAddressesAreRefusedWithoutHardcodingThem()
    {
        var nodes = RemoteStorageAddressPolicy.ParseAddresses("172.16.0.10, 172.16.0.11 172.16.0.12", "test");
        Assert.Equal(3, nodes.Count);
        // A node's LAN IP is otherwise an allowed RFC 1918 address; the node list refuses it.
        Assert.Equal("nfs4", RemoteStorageValidation.Validate(Nfs(server: "172.16.0.11"), null).FileSystemType);
        var refused = Assert.Throws<RemoteStorageValidationException>(
            () => RemoteStorageValidation.Validate(Nfs(server: "172.16.0.11"), null, null, nodes));
        Assert.Equal("server", refused.Field);
        Assert.Contains("belongs to a cluster node", refused.Message);
        // Direct policy check, including the IPv4-mapped IPv6 form; a non-node LAN IP passes.
        Assert.NotNull(RemoteStorageAddressPolicy.Refusal(System.Net.IPAddress.Parse("::ffff:172.16.0.10"),
            RemoteStorageAddressPolicy.DefaultDeniedNetworks, nodes));
        Assert.Null(RemoteStorageAddressPolicy.Refusal(System.Net.IPAddress.Parse("172.16.0.9"),
            RemoteStorageAddressPolicy.DefaultDeniedNetworks, nodes));
        // ParseAddresses: blank/null is empty; non-canonical or non-address text is rejected.
        Assert.Empty(RemoteStorageAddressPolicy.ParseAddresses(null, "test"));
        Assert.Empty(RemoteStorageAddressPolicy.ParseAddresses("  ", "test"));
        Assert.Throws<InvalidOperationException>(() => RemoteStorageAddressPolicy.ParseAddresses("172.16.0.300", "test"));
        Assert.Throws<InvalidOperationException>(() => RemoteStorageAddressPolicy.ParseAddresses("172.16.0.10/32", "test"));
    }

    [Fact]
    public void SourcesCanNameTheServerByAValidatedAddress()
    {
        var nfs = RemoteStorageValidation.Validate(Nfs(server: "nas.lan"), null);
        Assert.Null(nfs.ServerAddress);
        Assert.Equal("192.168.10.5:/srv/exports/code", nfs.SourceFor(System.Net.IPAddress.Parse("192.168.10.5")));
        Assert.Equal("[fd12::5]:/srv/exports/code", nfs.SourceFor(System.Net.IPAddress.Parse("fd12::5")));
        Assert.Equal(System.Net.IPAddress.Parse("192.168.1.10"),
            RemoteStorageValidation.Validate(Nfs(server: "192.168.1.10"), null).ServerAddress);
    }

    [Fact]
    public void OverlongHostnamesAndLabelsAreRefused()
    {
        Assert.Equal("server", FieldOf(() => RemoteStorageValidation.NormalizeServer(new string('a', 64) + ".lan", out _)));
        var longest = string.Join('.', new string('a', 63), new string('b', 63), new string('c', 63), new string('d', 61));
        Assert.Equal(253, RemoteStorageValidation.NormalizeServer(longest, out _).Length);
        Assert.Equal("server", FieldOf(() => RemoteStorageValidation.NormalizeServer(longest + "d", out _)));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("relative/path")]
    [InlineData("/srv//code")]
    [InlineData("/srv/code/")]
    [InlineData("/srv/../etc")]
    [InlineData("/srv/./code")]
    [InlineData("/srv/co de")]
    [InlineData("/srv/code,soft")]
    [InlineData("/srv/code:x")]
    [InlineData("/srv/$(id)")]
    [InlineData("/srv/code\n-o")]
    [InlineData("/srv/cöde")]
    public void InvalidExportsAreRefused(string? export) =>
        Assert.Equal("export", FieldOf(() => RemoteStorageValidation.Validate(new("nfs", "nas.lan", Export: export), null)));

    [Fact]
    public void ExportLengthIsBounded()
    {
        var component = new string('a', 255);
        Assert.Equal("export", FieldOf(() => RemoteStorageValidation.Validate(Nfs(export: "/" + component + "a"), null)));
        var longExport = string.Concat(Enumerable.Repeat("/" + new string('b', 200), 6));
        Assert.Equal("export", FieldOf(() => RemoteStorageValidation.Validate(Nfs(export: longExport), null)));
        Assert.Equal("nas.lan:/" + component, RemoteStorageValidation.Validate(Nfs(export: "/" + component), null).Source);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("code/sub")]
    [InlineData("..")]
    [InlineData(".")]
    [InlineData("co de")]
    [InlineData("code,vers=1.0")]
    [InlineData("code\\sub")]
    [InlineData("code%")]
    public void InvalidSharesAreRefused(string? share) =>
        Assert.Equal("share", FieldOf(() => RemoteStorageValidation.Validate(new("smb", "files.lan", Share: share), Credential)));

    [Fact]
    public void ShareNamesAllowHiddenAndPunctuatedNames()
    {
        Assert.Equal("//files.lan/Code$", RemoteStorageValidation.Validate(Smb(share: "Code$"), Credential).Source);
        Assert.Equal("//files.lan/a.b-c_d", RemoteStorageValidation.Validate(Smb(share: "a.b-c_d"), Credential).Source);
        Assert.Equal("share", FieldOf(() => RemoteStorageValidation.Validate(Smb(share: new string('s', 81)), Credential)));
    }

    [Theory]
    [InlineData("")]
    [InlineData("/absolute")]
    [InlineData("a//b")]
    [InlineData("a/")]
    [InlineData("../escape")]
    [InlineData("a/./b")]
    [InlineData("a b")]
    [InlineData("a,soft")]
    public void InvalidSubdirectoriesAreRefused(string subdirectory)
    {
        Assert.Equal("subdirectory", FieldOf(() => RemoteStorageValidation.Validate(Nfs(subdirectory: subdirectory), null)));
        Assert.Equal("subdirectory", FieldOf(() => RemoteStorageValidation.Validate(Smb(subdirectory: subdirectory), Credential)));
    }

    [Theory]
    [InlineData("soft")]
    [InlineData("softerr")]
    [InlineData("intr")]
    [InlineData("nolock")]
    [InlineData("bg")]
    [InlineData("sec=krb5")]
    [InlineData("vers=4.0")]
    [InlineData("vers=2")]
    [InlineData("proto=udp")]
    [InlineData("timeo=9")]
    [InlineData("timeo=601")]
    [InlineData("timeo=0100")]
    [InlineData("timeo=")]
    [InlineData("timeo")]
    [InlineData("retrans=0")]
    [InlineData("retrans=11")]
    [InlineData("nconnect=17")]
    [InlineData("hard=1")]
    [InlineData("hard,soft")]
    [InlineData("vers=4.2,nolock")]
    [InlineData("vers=4.2 soft")]
    [InlineData("Vers=4.2")]
    [InlineData("vers=4.2\n")]
    [InlineData("rw")]
    [InlineData("suid")]
    [InlineData("dev")]
    [InlineData("exec")]
    [InlineData("uid=0")]
    [InlineData("x-systemd.automount")]
    [InlineData("")]
    public void NfsOptionsOutsideTheAllowlistAreRefused(string option) =>
        Assert.Equal("options", FieldOf(() => RemoteStorageValidation.Validate(Nfs(options: option), null)));

    [Theory]
    [InlineData("uid=0")]
    [InlineData("gid=0")]
    [InlineData("uid=1000")]
    [InlineData("vers=1.0")]
    [InlineData("vers=2.1")]
    [InlineData("cache=loose")]
    [InlineData("file_mode=0444")]
    [InlineData("file_mode=0770 ")]
    [InlineData("file_mode=770")]
    [InlineData("file_mode=0778")]
    [InlineData("dir_mode=0670")]
    [InlineData("echo_interval=4")]
    [InlineData("echo_interval=121")]
    [InlineData("seal=yes")]
    [InlineData("username=admin")]
    [InlineData("password=secret")]
    [InlineData("credentials=/etc/shadow")]
    [InlineData("noperm")]
    [InlineData("sec=none")]
    [InlineData("guest")]
    [InlineData("hard")]
    [InlineData("nosharesock")]
    [InlineData("ip=10.0.0.1")]
    [InlineData("prefixpath=x")]
    public void SmbOptionsOutsideTheAllowlistAreRefused(string option) =>
        Assert.Equal("options", FieldOf(() => RemoteStorageValidation.Validate(Smb(options: option), Credential)));

    [Fact]
    public void OptionListsAreBoundedAndDuplicatesRefused()
    {
        Assert.Equal("options", FieldOf(() => RemoteStorageValidation.Validate(Nfs(options: ["hard", "hard"]), null)));
        Assert.Equal("options", FieldOf(() => RemoteStorageValidation.Validate(Nfs(options: ["vers=4.2", "vers=4.1"]), null)));
        Assert.Equal("options", FieldOf(() => RemoteStorageValidation.Validate(
            Nfs(options: Enumerable.Repeat("hard", RemoteStorageValidation.MaximumOptions + 1).ToArray()), null)));
        Assert.Equal("options", FieldOf(() => RemoteStorageValidation.Validate(Nfs(options: "timeo=" + new string('1', 64)), null)));
        var rejected = Assert.Throws<RemoteStorageValidationException>(() =>
            RemoteStorageValidation.Validate(Nfs(options: "a\u0001b=é"), null));
        Assert.DoesNotContain('\u0001', rejected.Message);
    }

    [Fact]
    public void KindsAndKindSpecificFieldsAreExclusive()
    {
        Assert.Equal("kind", FieldOf(() => RemoteStorageValidation.Validate(new("NFS", "nas.lan", Export: "/x"), null)));
        Assert.Equal("kind", FieldOf(() => RemoteStorageValidation.Validate(new("cifs", "nas.lan", Share: "x"), Credential)));
        Assert.Equal("kind", FieldOf(() => RemoteStorageValidation.Validate(new("local", "nas.lan"), null)));
        Assert.Equal("settings", FieldOf(() => RemoteStorageValidation.Validate(null, null)));
        Assert.Equal("share", FieldOf(() => RemoteStorageValidation.Validate(new("nfs", "nas.lan", Export: "/x", Share: "y"), null)));
        Assert.Equal("export", FieldOf(() => RemoteStorageValidation.Validate(new("smb", "files.lan", Export: "/x", Share: "y"), Credential)));
        Assert.Equal("credential", FieldOf(() => RemoteStorageValidation.Validate(Nfs(), Credential)));
        Assert.Equal("credential", FieldOf(() => RemoteStorageValidation.Validate(Smb(), null)));
        Assert.Equal("server", FieldOf(() => RemoteStorageValidation.Validate(Smb(server: "fd00::1"), Credential)));
        Assert.Equal("[fd00::1]:/x", RemoteStorageValidation.Validate(Nfs(server: "fd00::1", export: "/x"), null).Source);
    }

    [Theory]
    [InlineData("", "pw", null, "credential.username")]
    [InlineData("user,name", "pw", null, "credential.username")]
    [InlineData("user%pw", "pw", null, "credential.username")]
    [InlineData("DOMAIN\\user", "pw", null, "credential.username")]
    [InlineData("domain/user", "pw", null, "credential.username")]
    [InlineData("user\nname", "pw", null, "credential.username")]
    [InlineData(" user", "pw", null, "credential.username")]
    [InlineData("user", "", null, "credential.password")]
    [InlineData("user", "line\nbreak", null, "credential.password")]
    [InlineData("user", "carriage\rreturn", null, "credential.password")]
    [InlineData("user", "nul\0", null, "credential.password")]
    [InlineData("user", "pw", "", "credential.domain")]
    [InlineData("user", "pw", "bad domain", "credential.domain")]
    [InlineData("user", "pw", "bad\ndomain", "credential.domain")]
    public void InvalidCredentialsAreRefused(string username, string password, string? domain, string field) =>
        Assert.Equal(field, FieldOf(() => RemoteStorageValidation.ValidateCredential(new(username, password, domain))));

    [Fact]
    public void CredentialsAcceptPunctuatedPasswordsAndBoundLengths()
    {
        var credential = new SmbCredential("svc.harness", "p,a=ss w0rd;'\"$(id)`", "WORKGROUP");
        Assert.Same(credential, RemoteStorageValidation.ValidateCredential(credential));
        Assert.Equal("credential.password", FieldOf(() => RemoteStorageValidation.ValidateCredential(
            new("user", new string('p', RemoteStorageValidation.MaximumPasswordLength + 1)))));
        Assert.Equal("credential.username", FieldOf(() => RemoteStorageValidation.ValidateCredential(
            new(new string('u', RemoteStorageValidation.MaximumUsernameLength + 1), "pw"))));
    }
}
