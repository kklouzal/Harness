using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace Harness.Storage;

public enum RemoteStorageKind { Nfs, Smb }

/// <summary>
/// User-entered remote storage of one project (wire form, camelCase JSON). <c>kind</c> is
/// <c>nfs</c> (with <see cref="Export"/>) or <c>smb</c> (with <see cref="Share"/>);
/// <see cref="Subdirectory"/> is an optional relative path below the export or share;
/// <see cref="Options"/> are <c>name</c> or <c>name=value</c> strings from a per-kind allowlist.
/// </summary>
public sealed record RemoteStorageSettings(
    string Kind,
    string Server,
    string? Export = null,
    string? Share = null,
    string? Subdirectory = null,
    IReadOnlyList<string>? Options = null);

/// <summary>SMB logon. The password is write-only everywhere: never logged, returned or put in argv.</summary>
public sealed record SmbCredential(string Username, string Password, string? Domain = null)
{
    public override string ToString() => $"SmbCredential {{ Username = {Username}, Domain = {Domain}, Password = [redacted] }}";
}

/// <summary>
/// A request that passed <see cref="RemoteStorageValidation.Validate"/>: the exact mount source
/// and the complete, canonical option list (allowlisted user options plus the options Harness
/// always sets). Nothing user-controlled reaches a mount helper except through these values.
/// </summary>
public sealed record ValidatedRemoteStorage(
    RemoteStorageKind Kind,
    string Server,
    string Source,
    IReadOnlyList<string> Options,
    SmbCredential? Credential,
    string MountPath = "")
{
    /// <summary>The server's address when <see cref="Server"/> is an IP literal; null for a hostname.</summary>
    public IPAddress? ServerAddress => IPAddress.TryParse(Server, out var address) ? address : null;

    /// <summary>
    /// The mount source naming the server by a validated address (the helper resolves a hostname
    /// once, checks every address, and mounts by the chosen one, so DNS cannot change it between
    /// the check and the mount). SMB needs an IPv4 address (see <see cref="RemoteStorageValidation"/>).
    /// </summary>
    public string SourceFor(IPAddress address) => Kind == RemoteStorageKind.Nfs
        ? (address.AddressFamily == AddressFamily.InterNetworkV6 ? $"[{address}]" : address.ToString()) + ":" + MountPath
        : $"//{address}/{MountPath}";

    /// <summary>The kernel filesystem type the mount reports in mountinfo.</summary>
    public string FileSystemType => Kind == RemoteStorageKind.Smb ? "cifs"
        : Options.Contains("vers=3", StringComparer.Ordinal) ? "nfs" : "nfs4";

    public string OptionString => string.Join(',', Options);

    /// <summary>Identity of the mount configuration (source and options, never the credential).</summary>
    public string Identity => $"{FileSystemType} {Source} {OptionString}";

    public override string ToString() => $"ValidatedRemoteStorage {{ {Identity}, Credential = {(Credential is null ? "none" : "[redacted]")} }}";
}

/// <summary>
/// Where remote storage points, in canonical form (<see cref="RemoteStorageValidation.Locate"/>): the server as
/// <see cref="RemoteStorageValidation.NormalizeServer"/> returns it, the NFS export or SMB share, and the
/// subdirectory below it (empty for none). Mount options and credentials are not part of a location.
/// </summary>
public sealed record RemoteStorageLocation(RemoteStorageKind Kind, string Server, string Location, string Subdirectory)
{
    /// <summary>The path below the server: for NFS the export and subdirectory joined, for SMB the share and subdirectory.</summary>
    public string Path => Subdirectory.Length == 0 ? Location : Location == "/" ? "/" + Subdirectory : $"{Location}/{Subdirectory}";
}

/// <summary>A field-specific validation failure; <see cref="Exception.Message"/> is safe to show.</summary>
public sealed class RemoteStorageValidationException(string field, string message) : ArgumentException(message)
{
    public string Field { get; } = field;
}

/// <summary>
/// The one grammar for remote project storage. Every value is checked against a positive
/// grammar (never an escape list): hostnames and IP literals, export/share/subdirectory
/// components from a small character set, and options from per-kind allowlists with typed,
/// range-checked values. The output is used as separate argv elements by the helper, which never
/// invokes a shell, so a valid value cannot carry another option or argument.
/// </summary>
public static class RemoteStorageValidation
{
    /// <summary>The fixed workspace identity: server, execution containers and agent commands all run as 1654.</summary>
    public const int WorkspaceUid = 1654;
    public const int WorkspaceGid = 1654;
    public const int MaximumOptions = 16;
    public const int MaximumOptionLength = 64;
    public const int MaximumPathLength = 1024;
    public const int MaximumComponentLength = 255;
    public const int MaximumShareLength = 80;
    public const int MaximumUsernameLength = 256;
    public const int MaximumPasswordLength = 512;

    // Defaults chosen in docs/remote-storage.md ("Failure contract"): TCP, hard, 10 s first
    // retransmission and 3 retries before the kernel reports "not responding"; the stall bound
    // itself comes from Harness's watchdog, not from these values (hard mounts never time out).
    public const string DefaultNfsVersion = "4.2";
    public const int DefaultNfsTimeo = 100;
    public const int DefaultNfsRetrans = 3;
    public const string DefaultSmbVersion = "3.1.1";
    public const string DefaultSmbFileMode = "0770";
    public const string DefaultSmbDirectoryMode = "0770";
    public const string DefaultSmbCache = "strict";
    // cifs fails a request to a silent server only after several echo intervals (measured 186 s
    // at the kernel default of 60 s, 61.5-104.3 s at 15 s); a forced detach does not abort it.
    public const int DefaultSmbEchoInterval = 15;

    private static readonly string[] NfsVersions = ["3", "4.1", "4.2"];
    private static readonly string[] SmbVersions = ["3", "3.0", "3.02", "3.1.1", "3.11"];
    private static readonly string[] SmbCacheModes = ["strict", "none", "singleclient"];
    private static readonly string[] NfsOptionNames = ["vers", "hard", "timeo", "retrans", "proto", "nconnect"];
    private static readonly string[] SmbOptionNames =
        ["vers", "seal", "mfsymlinks", "uid", "gid", "file_mode", "dir_mode", "cache", "echo_interval"];

    public static RemoteStorageKind ParseKind(string? kind) => kind switch
    {
        "nfs" => RemoteStorageKind.Nfs,
        "smb" => RemoteStorageKind.Smb,
        _ => throw new RemoteStorageValidationException("kind", "Storage kind must be \"nfs\" or \"smb\".")
    };

    /// <summary>
    /// Validates settings against the grammar and, for an IP-literal server, the address policy with
    /// <paramref name="deniedNetworks"/> (default <see cref="RemoteStorageAddressPolicy.DefaultDeniedNetworks"/>)
    /// and <paramref name="nodeAddresses"/> (none by default).
    /// A hostname is checked by the helper after it resolves it (<see cref="RemoteStorageAddressPolicy"/>).
    /// </summary>
    public static ValidatedRemoteStorage Validate(RemoteStorageSettings? settings, SmbCredential? credential,
        IReadOnlyList<IPNetwork>? deniedNetworks = null, IReadOnlySet<IPAddress>? nodeAddresses = null)
    {
        if (settings is null) throw new RemoteStorageValidationException("settings", "Remote storage settings are required.");
        var location = Locate(settings.Kind, settings.Server, settings.Export, settings.Share, settings.Subdirectory);
        var (kind, server) = (location.Kind, location.Server);
        if (IPAddress.TryParse(server, out var literal)
            && RemoteStorageAddressPolicy.Refusal(literal, deniedNetworks ?? RemoteStorageAddressPolicy.DefaultDeniedNetworks,
                nodeAddresses) is { } refused)
            throw new RemoteStorageValidationException("server", refused);
        var options = settings.Options ?? [];
        if (options.Count > MaximumOptions)
            throw new RemoteStorageValidationException("options", $"At most {MaximumOptions} mount options are allowed.");
        var parsed = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var option in options)
        {
            var (name, value) = ParseOption(option);
            if (!parsed.TryAdd(name, value))
                throw new RemoteStorageValidationException("options", $"Mount option \"{name}\" is given more than once.");
        }

        if (kind == RemoteStorageKind.Nfs)
        {
            if (credential is not null)
                throw new RemoteStorageValidationException("credential", "NFS mounts use no stored credential (AUTH_SYS as uid 1654).");
            var host = server.Contains(':') ? $"[{server}]" : server;
            return new(kind, server, $"{host}:{location.Path}", NfsOptions(parsed), null, location.Path);
        }

        var validatedCredential = ValidateCredential(credential);
        return new(kind, server, $"//{server}/{location.Path}", SmbOptions(parsed), validatedCredential, location.Path);
    }

    /// <summary>
    /// Checks and canonicalizes where storage points, by the same grammar as <see cref="Validate"/>: the kind, the server,
    /// the export (NFS) or share (SMB), and an optional subdirectory (null for none). The one source of a location's identity
    /// for project settings and the roots an Administrator approves.
    /// </summary>
    public static RemoteStorageLocation Locate(string? kind, string? server, string? export, string? share, string? subdirectory)
    {
        var parsed = ParseKind(kind);
        var host = NormalizeServer(server, out var ipv6);
        var below = subdirectory is null ? "" : ValidateRelativePath(subdirectory, "subdirectory");
        if (parsed == RemoteStorageKind.Nfs)
        {
            if (share is not null)
                throw new RemoteStorageValidationException("share", "An NFS location has an export path, not a share name.");
            return new(parsed, host, ValidateExport(export), below);
        }
        if (export is not null)
            throw new RemoteStorageValidationException("export", "An SMB location has a share name, not an export path.");
        if (ipv6)
            throw new RemoteStorageValidationException("server", "Use a hostname or IPv4 address for an SMB server; IPv6 literals are not supported for SMB.");
        return new(parsed, host, ValidateShare(share), below);
    }

    public static SmbCredential ValidateCredential(SmbCredential? credential)
    {
        if (credential is null)
            throw new RemoteStorageValidationException("credential", "An SMB share needs a stored username and password.");
        var username = credential.Username;
        if (string.IsNullOrEmpty(username) || username.Length > MaximumUsernameLength
            || username.Any(c => char.IsControl(c) || c is ',' or '%' or '/' or '\\' or '=')
            || username.Trim() != username)
            throw new RemoteStorageValidationException("credential.username",
                $"SMB username must be 1-{MaximumUsernameLength} characters without control characters, spaces at either end, or , % / \\ = (put the domain in the domain field).");
        var password = credential.Password;
        if (string.IsNullOrEmpty(password) || password.Length > MaximumPasswordLength
            || password.Any(c => c is '\n' or '\r' or '\0'))
            throw new RemoteStorageValidationException("credential.password",
                $"SMB password must be 1-{MaximumPasswordLength} characters without line breaks or NUL.");
        if (credential.Domain is { } domain
            && (domain.Length is < 1 or > MaximumComponentLength || !domain.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_')))
            throw new RemoteStorageValidationException("credential.domain", "SMB domain must be 1-255 letters, digits, '.', '-' or '_' when given.");
        return credential;
    }

    /// <summary>
    /// A DNS hostname (lowercased), a dotted-quad IPv4 address, or an IPv6 literal (with or without
    /// brackets). Grammar only: which addresses are allowed is <see cref="RemoteStorageAddressPolicy"/>.
    /// </summary>
    public static string NormalizeServer(string? server, out bool ipv6)
    {
        ipv6 = false;
        const string message = "Server must be a DNS hostname or an IPv4/IPv6 address (no port, user, path or spaces).";
        if (string.IsNullOrEmpty(server) || server.Length > 253 + 2
            || !server.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or ':' or '[' or ']'))
            throw new RemoteStorageValidationException("server", message);
        if (server.Contains(':'))
        {
            var literal = server.StartsWith('[') && server.EndsWith(']') ? server[1..^1] : server;
            if (literal.Contains('[') || literal.Contains(']') || !IPAddress.TryParse(literal, out var v6)
                || v6.AddressFamily != AddressFamily.InterNetworkV6)
                throw new RemoteStorageValidationException("server", message);
            ipv6 = true;
            return v6.ToString();
        }
        if (server.Contains('[') || server.Contains(']') || server.Length > 253)
            throw new RemoteStorageValidationException("server", message);
        if (server.All(c => char.IsAsciiDigit(c) || c == '.'))
        {
            // Exactly four canonical decimal octets: resolvers also accept "10.1" or octal
            // "010.0.0.1", so anything numeric that is not a dotted quad is refused.
            var octets = server.Split('.');
            if (octets.Length != 4 || octets.Any(o => o.Length is < 1 or > 3 || o.Length > 1 && o[0] == '0'
                    || int.Parse(o, CultureInfo.InvariantCulture) > 255))
                throw new RemoteStorageValidationException("server", message);
            return server;
        }
        var labels = server.ToLowerInvariant().Split('.');
        if (labels.Any(label => label.Length is < 1 or > 63 || label[0] == '-' || label[^1] == '-')
            || labels[^1].All(char.IsAsciiDigit)
            // Address parsers and resolvers also read hexadecimal ("0xc0a80105", "192.168.1.0x5") as an address.
            || IPAddress.TryParse(server, out _))
            throw new RemoteStorageValidationException("server", message);
        return string.Join('.', labels);
    }

    private static string ValidateExport(string? export)
    {
        if (export is null)
            throw new RemoteStorageValidationException("export", "An NFS project needs an export path such as /srv/exports/code.");
        if (export == "/") return export;
        if (export.Length > MaximumPathLength || !export.StartsWith('/'))
            throw new RemoteStorageValidationException("export", "NFS export must be an absolute path such as /srv/exports/code.");
        ValidateComponents(export[1..], "export");
        return export;
    }

    private static string ValidateShare(string? share)
    {
        if (share is null || share.Length is < 1 or > MaximumShareLength || share is "." or ".."
            || !share.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_' or '$'))
            throw new RemoteStorageValidationException("share",
                $"SMB share must be one name of 1-{MaximumShareLength} letters, digits, '.', '-', '_' or '$' (subfolders go in the subdirectory field).");
        return share;
    }

    private static string ValidateRelativePath(string path, string field)
    {
        if (path.Length is < 1 or > MaximumPathLength || path.StartsWith('/'))
            throw new RemoteStorageValidationException(field, "Subdirectory must be a relative path such as team/project; omit it to use the share root.");
        ValidateComponents(path, field);
        return path;
    }

    private static void ValidateComponents(string path, string field)
    {
        foreach (var component in path.Split('/'))
            if (component.Length is < 1 or > MaximumComponentLength || component is "." or ".."
                || !component.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_' or '~' or '+'))
                throw new RemoteStorageValidationException(field,
                    "Path components must be 1-255 letters, digits, '.', '-', '_', '~' or '+', separated by single '/', without '.' or '..'.");
    }

    private static (string Name, string? Value) ParseOption(string? option)
    {
        if (string.IsNullOrEmpty(option) || option.Length > MaximumOptionLength)
            throw new RemoteStorageValidationException("options", "Each mount option must be 1-64 characters.");
        var equals = option.IndexOf('=');
        var name = equals < 0 ? option : option[..equals];
        var value = equals < 0 ? null : option[(equals + 1)..];
        if (name.Length == 0 || !name.All(c => c is >= 'a' and <= 'z' or '_')
            || value is not null && (value.Length == 0 || !value.All(c => char.IsAsciiLetterOrDigit(c) || c == '.')))
            throw new RemoteStorageValidationException("options",
                $"Mount option \"{Display(option)}\" is not of the form name or name=value (lowercase name; value of letters, digits and '.').");
        return (name, value);
    }

    private static List<string> NfsOptions(Dictionary<string, string?> parsed)
    {
        foreach (var name in parsed.Keys)
            if (!NfsOptionNames.Contains(name))
                throw new RemoteStorageValidationException("options", name is "soft" or "softerr"
                    ? "Soft NFS mounts are not supported: hard mounts keep git objects consistent, and Harness's stall watchdog bounds a stalled share."
                    : $"Mount option \"{name}\" is not allowed for NFS. Allowed: {string.Join(", ", NfsOptionNames)}.");
        var version = Choice(parsed, "vers", NfsVersions, DefaultNfsVersion);
        Flag(parsed, "hard");
        var timeo = Integer(parsed, "timeo", 10, 600, DefaultNfsTimeo);
        var retrans = Integer(parsed, "retrans", 1, 10, DefaultNfsRetrans);
        Choice(parsed, "proto", ["tcp"], "tcp");
        var options = new List<string> { $"vers={version}", "hard", "proto=tcp", $"timeo={timeo}", $"retrans={retrans}" };
        if (parsed.ContainsKey("nconnect")) options.Add($"nconnect={Integer(parsed, "nconnect", 1, 16, 1)}");
        // mount.nfs tries once (the helper bounds the attempt). NFSv3 needs rpc.statd for
        // network locks, which the helper does not run; locks stay local to the node.
        options.Add("retry=0");
        if (version == "3") options.Add("nolock");
        options.AddRange(["nosuid", "nodev"]);
        return options;
    }

    private static List<string> SmbOptions(Dictionary<string, string?> parsed)
    {
        foreach (var name in parsed.Keys)
            if (!SmbOptionNames.Contains(name))
                throw new RemoteStorageValidationException("options",
                    $"Mount option \"{name}\" is not allowed for SMB. Allowed: {string.Join(", ", SmbOptionNames)}.");
        var version = Choice(parsed, "vers", SmbVersions, DefaultSmbVersion);
        var seal = Flag(parsed, "seal");
        Flag(parsed, "mfsymlinks");
        var identity = WorkspaceUid.ToString(CultureInfo.InvariantCulture);
        Choice(parsed, "uid", [identity], identity);
        Choice(parsed, "gid", [WorkspaceGid.ToString(CultureInfo.InvariantCulture)], identity);
        var fileMode = Mode(parsed, "file_mode", DefaultSmbFileMode, 6, "read and write");
        var directoryMode = Mode(parsed, "dir_mode", DefaultSmbDirectoryMode, 7, "read, write and search");
        var cache = Choice(parsed, "cache", SmbCacheModes, DefaultSmbCache);
        var echo = Integer(parsed, "echo_interval", 5, 120, DefaultSmbEchoInterval);
        var options = new List<string> { $"vers={version}" };
        if (seal) options.Add("seal");
        // Keep the approved server as the SMB endpoint by disabling DFS referrals. The fixed
        // identity and mfsymlinks preserve workspace access and Git symlinks.
        options.AddRange(["mfsymlinks", $"uid={WorkspaceUid}", $"gid={WorkspaceGid}", $"file_mode={fileMode}",
            $"dir_mode={directoryMode}", $"cache={cache}", $"echo_interval={echo}", "nosuid", "nodev", "nodfs"]);
        return options;
    }

    private static bool Flag(Dictionary<string, string?> parsed, string name)
    {
        if (!parsed.TryGetValue(name, out var value)) return false;
        if (value is not null) throw new RemoteStorageValidationException("options", $"Mount option \"{name}\" takes no value.");
        return true;
    }

    private static string Choice(Dictionary<string, string?> parsed, string name, string[] allowed, string fallback)
    {
        if (!parsed.TryGetValue(name, out var value)) return fallback;
        if (value is null || !allowed.Contains(value, StringComparer.Ordinal))
            throw new RemoteStorageValidationException("options", $"Mount option \"{name}\" must be one of: {string.Join(", ", allowed)}.");
        return value;
    }

    private static int Integer(Dictionary<string, string?> parsed, string name, int minimum, int maximum, int fallback)
    {
        if (!parsed.TryGetValue(name, out var value)) return fallback;
        var number = value is { Length: >= 1 and <= 4 } && value.All(char.IsAsciiDigit) && (value.Length == 1 || value[0] != '0')
            ? int.Parse(value, CultureInfo.InvariantCulture)
            : -1;
        if (number < minimum || number > maximum)
            throw new RemoteStorageValidationException("options", $"Mount option \"{name}\" must be an integer from {minimum} to {maximum}.");
        return number;
    }

    private static string Mode(Dictionary<string, string?> parsed, string name, string fallback, int ownerBits, string meaning)
    {
        if (!parsed.TryGetValue(name, out var value)) return fallback;
        if (value is null || value.Length != 4 || value[0] != '0' || !value.All(c => c is >= '0' and <= '7'))
            throw new RemoteStorageValidationException("options", $"Mount option \"{name}\" must be an octal mode such as {fallback}.");
        if (((value[1] - '0') & ownerBits) != ownerBits)
            throw new RemoteStorageValidationException("options", $"Mount option \"{name}\" must give the workspace user {meaning} access.");
        return value;
    }

    // Echo only printable ASCII of a rejected option; control or non-ASCII text is replaced.
    private static string Display(string option) =>
        new(option.Take(MaximumOptionLength).Select(c => c is >= ' ' and <= '~' ? c : '?').ToArray());
}

/// <summary>
/// Which server addresses a project share may use (docs/remote-storage.md "Server addresses"). The
/// helper mounts as root on the node's host network, so a share address could otherwise reach the
/// node itself, link-local services or the cluster's pod and service networks, none of which a
/// pod may reach directly. Node addresses are not configured cluster facts: the helper derives its
/// own node's from its interfaces at every mount (<see cref="LocalAddresses"/>), and other nodes'
/// can be listed (<see cref="ParseAddresses"/>). RFC 1918 LAN addresses (a NAS) stay allowed. The
/// helper is authoritative: it resolves a hostname once, refuses the whole answer if any address is
/// refused, and mounts by the chosen address literal.
/// </summary>
public static class RemoteStorageAddressPolicy
{
    /// <summary>
    /// This cluster's pod network (kube-controller-manager <c>--cluster-cidr=172.16.64.0/18</c>; node
    /// podCIDRs 172.16.64.0/24, .65.0/24, .67.0/24) and service network (kube-apiserver
    /// <c>--service-cluster-ip-range=10.96.0.0/12</c>), read from the cluster on 2026-10-26.
    /// Override with <c>ProjectStorage:DeniedNetworks</c> (server) and
    /// <c>HARNESS_STORAGE_DENIED_NETWORKS</c> (helper); both must name the same list.
    /// </summary>
    public static readonly IReadOnlyList<IPNetwork> DefaultDeniedNetworks =
        [IPNetwork.Parse("172.16.64.0/18"), IPNetwork.Parse("10.96.0.0/12")];

    /// <summary>
    /// A comma- or space-separated CIDR list; null or blank means <see cref="DefaultDeniedNetworks"/>,
    /// <c>none</c> means no configured networks (the fixed refusals still apply).
    /// </summary>
    public static IReadOnlyList<IPNetwork> ParseNetworks(string? text, string setting)
    {
        if (string.IsNullOrWhiteSpace(text)) return DefaultDeniedNetworks;
        if (text.Trim() == "none") return [];
        var networks = new List<IPNetwork>();
        foreach (var item in text.Split([',', ' ', '\t', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (!IPNetwork.TryParse(item, out var network) || network.ToString() != item)
                throw new InvalidOperationException(
                    $"{setting} must list canonical CIDR networks such as 10.96.0.0/12 (comma separated), or none; \"{item}\" is not one.");
            networks.Add(network);
        }
        return networks;
    }

    /// <summary>
    /// A comma- or space-separated list of canonical IP addresses (other cluster nodes, which this
    /// host cannot see as its own); null or blank means none.
    /// </summary>
    public static IReadOnlySet<IPAddress> ParseAddresses(string? text, string setting)
    {
        var addresses = new HashSet<IPAddress>();
        if (string.IsNullOrWhiteSpace(text)) return addresses;
        foreach (var item in text.Split([',', ' ', '\t', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (!IPAddress.TryParse(item, out var address) || address.ToString() != item
                || address.AddressFamily == AddressFamily.InterNetworkV6 && address.ScopeId != 0)
                throw new InvalidOperationException(
                    $"{setting} must list canonical IP addresses such as 172.16.0.11 (comma separated); \"{item}\" is not one.");
            addresses.Add(Normalize(address));
        }
        return addresses;
    }

    /// <summary>
    /// The unicast addresses of this host's network interfaces. The helper uses the node's network
    /// namespace, so these are the node's own addresses (LAN, overlay and, with IPVS, service IPs).
    /// Fails (rather than returning a partial set) when the interfaces cannot be read.
    /// </summary>
    public static IReadOnlySet<IPAddress> LocalAddresses() =>
        NetworkInterface.GetAllNetworkInterfaces()
            .SelectMany(item => item.GetIPProperties().UnicastAddresses)
            .Select(item => Normalize(item.Address))
            .ToHashSet();

    /// <summary>
    /// Null when a share may use <paramref name="address"/>; otherwise the reason, safe to show.
    /// <paramref name="nodeAddresses"/> are this cluster's node addresses (normalized as by
    /// <see cref="ParseAddresses"/> and <see cref="LocalAddresses"/>).
    /// </summary>
    public static string? Refusal(IPAddress address, IReadOnlyList<IPNetwork> deniedNetworks,
        IReadOnlySet<IPAddress>? nodeAddresses = null)
    {
        address = Normalize(address);
        string? fixedClass;
        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            var bytes = address.GetAddressBytes();
            fixedClass = bytes[0] == 0 ? "an unspecified address"
                : bytes[0] == 127 ? "a loopback address"
                : bytes[0] == 169 && bytes[1] == 254 ? "a link-local address"
                : bytes[0] is >= 224 and <= 239 ? "a multicast address"
                : address.Equals(IPAddress.Broadcast) ? "the broadcast address"
                : null;
        }
        else if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            fixedClass = address.Equals(IPAddress.IPv6Any) ? "an unspecified address"
                : address.Equals(IPAddress.IPv6Loopback) ? "a loopback address"
                : address.IsIPv6LinkLocal ? "a link-local address"
                : address.IsIPv6Multicast ? "a multicast address"
                : null;
        }
        else return "Server address must be an IPv4 or IPv6 address.";
        if (fixedClass is not null)
            return $"Server address {address} is {fixedClass}; a project share must be on another host on the network.";
        if (nodeAddresses is not null && nodeAddresses.Contains(address))
            return $"Server address {address} belongs to a cluster node; a project share must be on another host on the network.";
        foreach (var network in deniedNetworks)
            if (network.Contains(address))
                return $"Server address {address} is inside {network}, a network Harness does not mount shares from (the cluster's pod or service network by default).";
        return null;
    }

    // IPv4-mapped IPv6 is judged as IPv4; a zone (scope) does not change which host an address names.
    private static IPAddress Normalize(IPAddress address) =>
        address.IsIPv4MappedToIPv6 ? address.MapToIPv4()
        : address.AddressFamily == AddressFamily.InterNetworkV6 && address.ScopeId != 0 ? new IPAddress(address.GetAddressBytes())
        : address;
}
