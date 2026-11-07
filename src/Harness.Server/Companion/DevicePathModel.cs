/// <summary>
/// Device path semantics for the device protections (docs/design/device-protections.md "Analysers"):
/// purely lexical, with no file-system access. Windows is case-insensitive, accepts <c>/</c> and
/// <c>\</c>, and has drive letters and UNC shares; POSIX (Linux, macOS) is case-sensitive. Symbolic
/// links cannot be resolved on the server, so <c>..</c> is normalised lexically.
/// </summary>
internal sealed class DevicePathModel
{
    internal static readonly DevicePathModel Windows = new(windows: true, macOs: false);
    internal static readonly DevicePathModel Linux = new(windows: false, macOs: false);
    internal static readonly DevicePathModel MacOs = new(windows: false, macOs: true);

    private DevicePathModel(bool windows, bool macOs)
    {
        IsWindows = windows;
        IsMacOs = macOs;
    }

    /// <summary>The model for the OS a device reports; anything but Windows and macOS is POSIX like Linux.</summary>
    internal static DevicePathModel For(string? os) => os?.Trim().ToLowerInvariant() switch
    {
        "windows" => Windows,
        "macos" or "darwin" => MacOs,
        _ => Linux,
    };

    internal bool IsWindows { get; }
    internal bool IsMacOs { get; }
    internal char Separator => IsWindows ? '\\' : '/';

    /// <summary>How paths are compared for approval (the spec's per-OS case rule).</summary>
    internal StringComparison Comparison => IsWindows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    /// <summary>
    /// How protected names are compared. macOS volumes are case-insensitive by default, so a protected
    /// location also matches in another case there; that only ever asks more, never less.
    /// </summary>
    internal StringComparison ProtectedComparison => IsWindows || IsMacOs ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    /// <summary>The normalised form of an absolute path, or null when it is not absolute.</summary>
    internal string? NormalizeAbsolute(string path)
    {
        if (string.IsNullOrEmpty(path) || path.Contains('\0')) return null;
        return IsWindows ? NormalizeWindows(path) : path.StartsWith('/') ? Join("/", Components(path, 0, [])!) : null;
    }

    /// <summary>
    /// Resolves a written path against a normalised absolute directory (null when the directory is
    /// unknown). Null when the path cannot be resolved: relative without a directory, a Windows path
    /// relative to another drive's current directory, or a device namespace path.
    /// </summary>
    internal string? Resolve(string path, string? directory)
    {
        if (string.IsNullOrEmpty(path) || path.Contains('\0')) return null;
        if (NormalizeAbsolute(path) is { } absolute) return absolute;
        if (!IsWindows) return directory is null ? null : NormalizeAbsolute(directory + "/" + path);
        var text = path.Replace('/', '\\');
        if (text.StartsWith(@"\\", StringComparison.Ordinal)) return null; // an incomplete UNC or device path
        if (directory is null) return null;
        if (text.StartsWith('\\')) return NormalizeAbsolute(Root(directory) + text[1..]);
        if (text.Length >= 2 && char.IsAsciiLetter(text[0]) && text[1] == ':')
        {
            // C:name is relative to drive C's own current directory, known only when it is this one's drive.
            return Root(directory).Length == 3 && char.ToUpperInvariant(directory[0]) == char.ToUpperInvariant(text[0])
                ? NormalizeAbsolute(directory + "\\" + text[2..]) : null;
        }
        return NormalizeAbsolute(directory + "\\" + text);
    }

    /// <summary>Whether normalised <paramref name="path"/> is <paramref name="folder"/> or lies beneath it.</summary>
    internal bool IsWithin(string path, string folder, StringComparison? comparison = null)
    {
        var compare = comparison ?? Comparison;
        if (path.Equals(folder, compare)) return true;
        var prefix = folder.EndsWith(Separator) ? folder : folder + Separator;
        return path.StartsWith(prefix, compare);
    }

    /// <summary>The root of a normalised path: <c>/</c>, <c>C:\</c> or <c>\\server\share</c>.</summary>
    internal string Root(string normalized)
    {
        if (!IsWindows) return "/";
        if (!normalized.StartsWith(@"\\", StringComparison.Ordinal)) return normalized[..3];
        var share = normalized.IndexOf('\\', normalized.IndexOf('\\', 2) + 1);
        return share < 0 ? normalized : normalized[..share];
    }

    internal bool IsRoot(string normalized) => normalized.Length == Root(normalized).Length;

    /// <summary>The components after the root.</summary>
    internal string[] ComponentsOf(string normalized)
    {
        var rest = normalized[Root(normalized).Length..].TrimStart(Separator);
        return rest.Length == 0 ? [] : rest.Split(Separator);
    }

    /// <summary>The folders containing a normalised path, shallowest first, excluding the root and the path itself.</summary>
    internal IReadOnlyList<string> Ancestors(string normalized)
    {
        var root = Root(normalized);
        var components = ComponentsOf(normalized);
        var ancestors = new List<string>(components.Length);
        for (var count = 1; count < components.Length; count++)
            ancestors.Add(Join(root, components.Take(count)));
        return ancestors;
    }

    /// <summary>A normalised path below a normalised folder.</summary>
    internal string Combine(string folder, params string[] components) =>
        Join(Root(folder), ComponentsOf(folder).Concat(components));

    private string Join(string root, IEnumerable<string> components)
    {
        var rest = string.Join(Separator, components);
        if (rest.Length == 0) return root;
        return root.EndsWith(Separator) ? root + rest : root + Separator + rest;
    }

    private string? NormalizeWindows(string path)
    {
        var text = path.Replace('/', '\\');
        // Win32 file namespace (\\?\) and device namespace (\\.\) prefixes: a drive or UNC path after
        // them is the same file; any other device (\\.\PhysicalDrive0) is not a file-system path.
        if (text.StartsWith(@"\\?\", StringComparison.Ordinal) || text.StartsWith(@"\\.\", StringComparison.Ordinal))
        {
            var rest = text[4..];
            if (rest.StartsWith(@"UNC\", StringComparison.OrdinalIgnoreCase)) text = @"\\" + rest[4..];
            else if (rest.Length >= 3 && char.IsAsciiLetter(rest[0]) && rest[1] == ':' && rest[2] == '\\') text = rest;
            else return null;
        }
        if (text.StartsWith(@"\\", StringComparison.Ordinal))
        {
            var parts = text[2..].Split('\\');
            if (parts.Length < 2 || parts[0].Length == 0 || parts[1].Length == 0 || parts[0] is "." or "?") return null;
            var rest = string.Join('\\', parts.Skip(2));
            // This computer's administrative share of a drive (\\localhost\C$\Windows) is that drive.
            if (parts[0].ToLowerInvariant() is "localhost" or "127.0.0.1" or "::1" or "0:0:0:0:0:0:0:1"
                && parts[1].Length == 2 && char.IsAsciiLetter(parts[1][0]) && parts[1][1] == '$')
                return Components(rest, 0, []) is { } local ? Join(char.ToUpperInvariant(parts[1][0]) + @":\", local) : null;
            return Components(rest, 0, []) is { } shared ? Join(@"\\" + parts[0] + "\\" + parts[1], shared) : null;
        }
        if (text.Length >= 3 && char.IsAsciiLetter(text[0]) && text[1] == ':' && text[2] == '\\')
            return Components(text, 3, []) is { } components ? Join(char.ToUpperInvariant(text[0]) + @":\", components) : null;
        return null;
    }

    // Null when a Windows name is only dots and spaces other than . and ..: Win32 may read ".. " as .. or as a name, so its place is unknown.
    private List<string>? Components(string text, int start, List<string> components)
    {
        foreach (var raw in text[start..].Split(IsWindows ? '\\' : '/'))
        {
            if (IsWindows && raw.Length > 0 && raw is not ("." or "..") && raw.All(character => character is '.' or ' ')) return null;
            // Win32 drops trailing dots and spaces from each name, so C:\Windows. is C:\Windows.
            var part = IsWindows && raw is not ("." or "..") ? raw.TrimEnd('.', ' ') : raw;
            if (part is "" or ".") continue;
            if (part == "..")
            {
                if (components.Count > 0) components.RemoveAt(components.Count - 1);
                continue;
            }
            components.Add(part);
        }
        return components;
    }

    /// <summary>
    /// Whether a written Windows name may be the 8.3 short name of <paramref name="longName"/>
    /// (PROGRA~1 for Program Files). Used only where a match asks more.
    /// </summary>
    internal bool MayBeShortName(string written, string longName)
    {
        if (!IsWindows) return false;
        var tilde = written.IndexOf('~');
        if (tilde is < 1 or > 6 || tilde + 1 >= written.Length) return false;
        var tail = written[(tilde + 1)..];
        var dot = tail.IndexOf('.');
        if (!(dot < 0 ? tail : tail[..dot]).All(char.IsAsciiDigit) || (dot < 0 ? tail.Length : dot) == 0) return false;
        var compact = new string(longName.Where(character => character is not (' ' or '.')).ToArray());
        return compact.StartsWith(written[..tilde], StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Whether a written component names <paramref name="expected"/> on this OS (protected comparison).</summary>
    internal bool NamesComponent(string written, string expected) =>
        written.Equals(expected, ProtectedComparison) || MayBeShortName(written, expected);
}
