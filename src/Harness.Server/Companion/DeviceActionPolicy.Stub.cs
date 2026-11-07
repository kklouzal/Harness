// TEMPORARY STUB (audit2/devconfirm): stands in for devpolicy's DeviceActionPolicy.cs so the confirmation
// plumbing builds and tests before that lands. The primary deletes this file at integration. It implements the
// "Interfaces" section of docs/design/device-protections.md with deliberately small behaviour: `rm`, `del` or
// `Remove-Item` of an absolute path outside the approved folders asks (DeleteOutsideFolders), and `sudo` asks
// (Catastrophic). Nothing else is classified. IsApprovableFolder refuses roots, the home and its ancestors, system folders
// and the protected locations of the spec's lists.

internal sealed record DeviceActionRequest(
    string ToolName,
    string Os,
    string? Shell,
    string? Command,
    string? WorkingDirectory,
    IReadOnlyList<string> WritePaths,
    string Home,
    IReadOnlyList<string> ApprovedFolders);

internal enum DeviceActionKind { DeleteOutsideFolders, Catastrophic, ProtectedPath }

internal sealed record DeviceActionFinding(
    DeviceActionKind Kind,
    string Reason,
    IReadOnlyList<string> Targets,
    IReadOnlyList<string> FolderChoices);

internal sealed record DeviceActionDecision(IReadOnlyList<DeviceActionFinding> Findings)
{
    internal bool RequiresConfirmation => Findings.Count > 0;
    internal bool OnceOnly => Findings.Any(f => f.Kind is not DeviceActionKind.DeleteOutsideFolders);
}

internal static class DeviceActionPolicy
{
    internal static DeviceActionDecision Classify(DeviceActionRequest request)
    {
        var findings = new List<DeviceActionFinding>();
        if (request.Command is not { } command) return new(findings);
        var words = command.Split([' ', '\t', ';', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries);
        for (var index = 0; index < words.Length; index++)
        {
            if (words[index] == "sudo")
                findings.Add(new(DeviceActionKind.Catastrophic, "sudo runs a command with elevated rights.", ["sudo"], []));
            if (words[index] is not ("rm" or "del" or "Remove-Item")) continue;
            for (var next = index + 1; next < words.Length && !words[next].StartsWith('-'); next++)
            {
                var target = words[next].Trim('"', '\'');
                if (!IsAbsolute(request.Os, target) || request.ApprovedFolders.Any(folder => IsWithin(request.Os, target, folder))) continue;
                findings.Add(new(DeviceActionKind.DeleteOutsideFolders, $"{words[index]} deletes {target}, outside the approved folders.",
                    [target], Choices(request.Os, target, request.Home)));
            }
        }
        return new(findings);
    }

    internal static IReadOnlyList<string> DefaultApprovedFolders(string os, string home) => Windows(os)
        ? [Join(os, home, "Harness"), Join(os, home, @"AppData\Local\Temp")]
        : [Join(os, home, "Harness"), "/tmp", "/var/tmp"];

    internal static bool IsWithin(string os, string path, string folder)
    {
        var comparison = Windows(os) ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var (target, root) = (Normalize(os, path), Normalize(os, folder));
        var separator = Windows(os) ? '\\' : '/';
        return string.Equals(target, root, comparison)
            || target.StartsWith(root.EndsWith(separator) ? root : root + separator, comparison);
    }

    // A folder whose approval would make deletes free where they must always ask: a root, the home folder or an ancestor of
    // it, a system folder or anything inside one, or a location of files that run code later.
    internal static bool IsApprovableFolder(string os, string home, string path)
    {
        var folder = Normalize(os, path);
        if (folder.Length == 0 || IsWithin(os, home, folder)) return false;
        string[] system = Windows(os)
            ? [.. "CDEFGHIJ".Select(drive => $@"{drive}:\Windows"), .. "CDEFGHIJ".Select(drive => $@"{drive}:\ProgramData")]
            : ["/bin", "/boot", "/dev", "/etc", "/lib", "/lib64", "/proc", "/root", "/sbin", "/sys", "/usr", "/System", "/Library"];
        string[] protectedHome = Windows(os)
            ? [@"AppData\Roaming\Microsoft\Windows\Start Menu\Programs\Startup", ".ssh"]
            : [".ssh", ".config/autostart", ".config/systemd/user", "Library/LaunchAgents"];
        if (system.Any(root => IsWithin(os, folder, root)) || protectedHome.Any(name => IsWithin(os, folder, Join(os, home, name)))) return false;
        if (Windows(os) && folder.Length > 3 && folder[3..].StartsWith("Program Files", StringComparison.OrdinalIgnoreCase)) return false;
        string[] critical = Windows(os) ? [] : ["/opt", "/var", "/Applications", "/Users", "/home"];
        return !critical.Any(root => string.Equals(root, folder, StringComparison.Ordinal));
    }

    private static bool Windows(string os) => string.Equals(os, "windows", StringComparison.OrdinalIgnoreCase);

    private static bool IsAbsolute(string os, string path) => Windows(os)
        ? path.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] is '\\' or '/'
        : path.StartsWith('/');

    private static string Normalize(string os, string path) => Windows(os) ? path.Replace('/', '\\').TrimEnd('\\') : path.TrimEnd('/');

    private static string Join(string os, string folder, string name) => Normalize(os, folder) + (Windows(os) ? '\\' : '/') + name;

    // Each ancestor of the target, shallowest first, never a root, the home folder itself or an ancestor of it.
    private static IReadOnlyList<string> Choices(string os, string target, string home)
    {
        var separator = Windows(os) ? '\\' : '/';
        var parts = Normalize(os, target).Split(separator);
        var choices = new List<string>();
        for (var count = 2; count < parts.Length; count++)
        {
            var folder = string.Join(separator, parts[..count]);
            if (folder.Length == 0 || IsWithin(os, home, folder)) continue;
            choices.Add(folder);
        }
        return choices;
    }
}
