// Device protections (docs/design/device-protections.md): which node-targeted calls need the
// owner's confirmation before they run on an enrolled device. Pure: no I/O and no database. These
// checks are guardrails against accidents, not a security boundary: devices have no OS sandbox,
// and a command that deletes through a program, a script or another tool is not seen here.

/// <param name="ToolName">exec, exec_interactive (start or input line), file_write, file_edit, file_create or node_copy.</param>
/// <param name="Os">windows, linux or macos, as the device reports it.</param>
/// <param name="Shell">The resolved shell for exec and exec_interactive: bash, sh, zsh, dash, fish, pwsh, powershell or cmd.</param>
/// <param name="Command">The command or submitted input line; null for file tools.</param>
/// <param name="WorkingDirectory">
/// The absolute device path the command runs in (route cwd or home). Null when it is unknown, for example
/// an input line after the terminal may have changed directory: relative delete targets then ask, and the
/// temp variables, which an earlier line may have changed too, are not trusted.
/// </param>
/// <param name="WritePaths">Absolute device paths a file tool writes (a node_copy destination included).</param>
/// <param name="Home">The device's reported home.</param>
/// <param name="ApprovedFolders">The device's approved folders.</param>
/// <param name="Aliases">For a terminal's line: the aliases its earlier lines and start command defined (<see cref="DeviceActionPolicy.AliasesAfter(DeviceActionRequest)"/>).</param>
internal sealed record DeviceActionRequest(
    string ToolName,
    string Os,
    string? Shell,
    string? Command,
    string? WorkingDirectory,
    IReadOnlyList<string> WritePaths,
    string Home,
    IReadOnlyList<string> ApprovedFolders,
    IReadOnlyList<DeviceAlias>? Aliases = null);

internal enum DeviceActionKind { DeleteOutsideFolders, Catastrophic, ProtectedPath }

/// <param name="Reason">One short sentence for the user and the model.</param>
/// <param name="Targets">Resolved device paths, or the unresolved text.</param>
/// <param name="FolderChoices">
/// DeleteOutsideFolders only: folders the user may approve, shallowest to deepest; never a root, the
/// home folder, one of its ancestors or a system folder. May be empty.
/// </param>
internal sealed record DeviceActionFinding(
    DeviceActionKind Kind,
    string Reason,
    IReadOnlyList<string> Targets,
    IReadOnlyList<string> FolderChoices);

/// <param name="Unlisted">
/// Findings past <see cref="DeviceActionPolicy.MaxFindings"/>: counted, not listed. Any make the call once-only, so no
/// grant can cover a target nobody was shown.
/// </param>
internal sealed record DeviceActionDecision(IReadOnlyList<DeviceActionFinding> Findings, int Unlisted = 0)
{
    internal bool RequiresConfirmation => Findings.Count > 0 || Unlisted > 0;
    internal bool OnceOnly => Unlisted > 0 || Findings.Any(f => f.Kind is not DeviceActionKind.DeleteOutsideFolders);

    /// <summary>Every finding, listed or not.</summary>
    internal int Count => Findings.Count + Unlisted;

    /// <summary>One call's decision from several classified requests (a terminal input's lines, read with each of its shells).</summary>
    internal static DeviceActionDecision Combine(IReadOnlyList<DeviceActionDecision> decisions) =>
        decisions.Count == 1 ? decisions[0]
            : new([.. decisions.SelectMany(decision => decision.Findings).DistinctBy(finding => (finding.Kind, finding.Reason))],
                decisions.Sum(decision => decision.Unlisted));
}

internal static class DeviceActionPolicy
{
    /// <summary>At most this many findings are listed; more are counted in <see cref="DeviceActionDecision.Unlisted"/>.</summary>
    internal const int MaxFindings = 32;
    private const int MaxDisplay = 300;

    // The server loads the same library as a DI singleton for deny rules; this lazily loaded,
    // immutable copy keeps Classify's specified static signature. NativeLibrary loads are reference
    // counted, so both share one mapping for the process lifetime. Parsing is reentrant.
    private static readonly Lazy<BashParserLibrary> SharedParser =
        new(BashParserLibrary.FromApplicationDirectory, LazyThreadSafetyMode.ExecutionAndPublication);

    internal static DeviceActionDecision Classify(DeviceActionRequest request) =>
        Classify(request, SharedParser.Value.Parser);

    /// <summary>Classifies with an explicit Bash parser; null means the parser is unavailable.</summary>
    internal static DeviceActionDecision Classify(DeviceActionRequest request, IBashParser? parser)
    {
        ArgumentNullException.ThrowIfNull(request);
        var rules = new DeviceRules(request);
        var findings = new List<DeviceActionFinding>();
        if (request.Command is { } command)
        {
            var analysis = new DeviceShellAnalysis(rules.Paths, parser, request.Aliases);
            analysis.Analyze(request.Shell, command);
            foreach (var fact in analysis.Catastrophes) findings.Add(rules.Catastrophic(fact.Reason, fact.Subject));
            foreach (var change in analysis.PermissionChanges) rules.PermissionChange(change, findings);
            foreach (var delete in analysis.Deletes) rules.Delete(delete, findings);
            foreach (var write in analysis.Writes)
                foreach (var path in write.Paths) rules.Write(path, "Writes", findings);
            // A write through a folder variable this command does not trust (a terminal's later line, or a command that may
            // change it) is not placed above. With the variable's usual value it may be a protected file, and the variable may
            // well still hold that value, so it asks too (fail closed). Only writes are read this way: a delete through such a
            // variable already asks as a path that can't be known.
            // XDG_CONFIG_HOME and XDG_DATA_HOME are read this way only: what they hold on the device is not known here.
            if ((!rules.Paths.TrustsVariables && DeviceShellAnalysis.MentionsFolderVariable(command))
                || (!rules.Paths.Model.IsWindows && DeviceShellAnalysis.MentionsXdgFolder(command)))
            {
                var usual = new DeviceShellAnalysis(rules.Paths.WithUsualVariables(), parser, request.Aliases);
                usual.Analyze(request.Shell, command);
                foreach (var write in usual.Writes)
                    foreach (var path in write.Paths) rules.Write(path, "Writes", findings);
            }
        }
        foreach (var written in request.WritePaths)
        {
            var verb = request.ToolName == "node_copy" ? "Copies a file to" : "Writes";
            if (rules.Paths.Model.Resolve(written, rules.Paths.WorkingDirectory) is { } path) rules.Write(path, verb, findings);
            else
            {
                // A path this model cannot place (\\?\GLOBALROOT\…, a volume GUID) may be a protected one: it asks.
                var text = Display(written);
                findings.Add(new(DeviceActionKind.ProtectedPath, $"{verb} {text}, a path that can't be checked before it runs, so it may be a protected file.",
                    [text], []));
            }
        }
        return Bound(findings);
    }

    /// <summary>
    /// The aliases a terminal has once a command ran in it (its start command or a submitted line): those it had and those the
    /// command defines, so a later line's uses of them are read with their text (device-protections.md "Aliases").
    /// </summary>
    internal static IReadOnlyList<DeviceAlias> AliasesAfter(DeviceActionRequest request) => AliasesAfter(request, SharedParser.Value.Parser);

    internal static IReadOnlyList<DeviceAlias> AliasesAfter(DeviceActionRequest request, IBashParser? parser)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Command is not { } command) return request.Aliases ?? [];
        var analysis = new DeviceShellAnalysis(new DeviceRules(request).Paths, parser, request.Aliases);
        analysis.Analyze(request.Shell, command);
        return analysis.Aliases;
    }

    /// <summary>The folders a device starts with: <c>&lt;home&gt;/Harness</c> plus the OS temporary folders.</summary>
    internal static IReadOnlyList<string> DefaultApprovedFolders(string os, string home)
    {
        var model = DevicePathModel.For(os);
        var folders = new List<string>();
        if (model.NormalizeAbsolute(home) is { } normalized)
        {
            folders.Add(model.Combine(normalized, "Harness"));
            if (model.IsWindows) folders.Add(WindowsTemp(model, normalized));
        }
        if (model.IsMacOs) folders.AddRange([PosixTemp, "/private/tmp", MacOsUserTemp]);
        else if (!model.IsWindows) folders.AddRange([PosixTemp, "/var/tmp"]);
        return folders;
    }

    // The OS temporary folders, shared by the defaults and the temp variables (DevicePathContext.TempFolder): /tmp; on
    // macOS also the per-user folders under /private/var/folders, where $TMPDIR lies; on Windows <home>\AppData\Local\Temp.
    internal const string PosixTemp = "/tmp";
    internal const string MacOsUserTemp = "/private/var/folders";

    internal static string WindowsTemp(DevicePathModel model, string home) => model.Combine(home, "AppData", "Local", "Temp");

    /// <summary>
    /// Whether a folder may be on the device's approved list: false for a root, the home folder or its
    /// ancestors, critical and system folders and anything inside them, and the protected locations
    /// (SSH, autostart, LaunchAgents, Startup, the companion's folders) with anything inside or around them.
    /// </summary>
    internal static bool IsApprovableFolder(string os, string home, string path)
    {
        var rules = new DeviceRules(os, home, null, []);
        return DevicePathModel.For(os).NormalizeAbsolute(path) is { } normalized && rules.IsApprovable(normalized);
    }

    /// <summary>Whether <paramref name="path"/> is <paramref name="folder"/> or lies beneath it, with the device's path semantics.</summary>
    internal static bool IsWithin(string os, string path, string folder)
    {
        var model = DevicePathModel.For(os);
        return model.NormalizeAbsolute(path) is { } normalizedPath && model.NormalizeAbsolute(folder) is { } normalizedFolder
            && model.IsWithin(normalizedPath, normalizedFolder);
    }

    /// <summary>A terminal line too long to keep whole, so it cannot be read before it runs (fail closed).</summary>
    internal static readonly DeviceActionDecision TooLongTerminalLine = new([new(DeviceActionKind.Catastrophic,
        "Submits a terminal line too long to check before it runs.", [], [])]);

    /// <summary>A terminal line that history expansion (<c>!!</c>, <c>!rm</c>, <c>^a^b</c>) replaces with text from the
    /// shell's history, which cannot be read before it runs (fail closed).</summary>
    internal static readonly DeviceActionDecision HistoryTerminalLine = new([new(DeviceActionKind.Catastrophic,
        "Submits a terminal line that runs a command from the shell's history (!), which can't be checked before it runs.", [], [])]);

    internal static string Display(string text) => TextBounds.BoundDiagnostic(text.ReplaceLineEndings(" ").Trim(), MaxDisplay);

    private static DeviceActionDecision Bound(List<DeviceActionFinding> findings)
    {
        var distinct = new List<DeviceActionFinding>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        // Catastrophic findings first: they decide the card's scopes and matter most to read.
        foreach (var finding in findings.OrderBy(finding => finding.Kind == DeviceActionKind.Catastrophic ? 0 : 1))
            if (seen.Add(finding.Kind + "\n" + finding.Reason)) distinct.Add(finding);
        return distinct.Count <= MaxFindings ? new(distinct) : new([.. distinct.Take(MaxFindings)], distinct.Count - MaxFindings);
    }
}

/// <summary>The resolved home, working directory and path semantics of one request.</summary>
/// <param name="tempVariables">
/// Whether the standard temp variables still name the OS temp folder: false when the shell's state is unknown (no
/// working directory, as for a terminal's later lines) or the command itself may change them.
/// </param>
/// <param name="homeVariables">
/// Whether <c>~</c>, <c>$HOME</c>, <c>%USERPROFILE%</c> and <c>$env:USERPROFILE</c> still name the device's home: false when
/// the command itself may change HOME or USERPROFILE (devint C3), as for the temp variables.
/// </param>
/// <param name="appDataVariables">
/// Whether the Windows app-data and system-folder variables (APPDATA, LOCALAPPDATA, PROGRAMDATA, WINDIR, SYSTEMROOT,
/// PROGRAMFILES, PROGRAMW6432, PROGRAMFILES(X86)) still name their usual folders: the temp variables' rule.
/// </param>
internal sealed class DevicePathContext(DevicePathModel model, string? home, string? workingDirectory, bool tempVariables = false,
    bool homeVariables = true, bool appDataVariables = false, bool xdgVariables = false)
{
    internal DevicePathModel Model { get; } = model;

    /// <summary>Whether every folder variable names its usual folder here.</summary>
    internal bool TrustsVariables => tempVariables && homeVariables && appDataVariables;

    /// <summary>This context with every folder variable taken at its usual value, whatever this command may do to it.</summary>
    internal DevicePathContext WithUsualVariables() => new(Model, home, WorkingDirectory, tempVariables: true, homeVariables: true, appDataVariables: true,
        xdgVariables: true);

    /// <summary>The folder XDG_CONFIG_HOME or XDG_DATA_HOME usually names, or null outside <see cref="WithUsualVariables"/>.</summary>
    internal string? XdgFolder(string name) => (xdgVariables, home, name) switch
    {
        (true, not null, "XDG_CONFIG_HOME") => Model.Combine(home, ".config"),
        (true, not null, "XDG_DATA_HOME") => Model.Combine(home, ".local", "share"),
        _ => null,
    };

    /// <summary>The home that <c>~</c> and the home variables expand to; null when unknown or not trusted, so such a target asks.</summary>
    internal string? Home { get; } = homeVariables ? home : null;
    internal string? WorkingDirectory { get; } = workingDirectory;

    /// <summary>
    /// The folder a standard temp variable names on the device, or null. On Windows %TEMP% and %TMP% ($env:TEMP and
    /// $env:TMP) are <c>&lt;home&gt;\AppData\Local\Temp</c>. On POSIX $TMPDIR, $TEMP and $TMP are /tmp, and on macOS
    /// $TMPDIR is <c>/private/var/folders</c>, the folder its per-user value lies in. A deeper real value only makes a
    /// <c>..</c> that leaves it ask sooner. A POSIX variable may also be unset; the Bash reader checks that case too.
    /// </summary>
    internal string? TempFolder(string name)
    {
        if (!tempVariables) return null;
        if (Model.IsWindows)
            return home is { } windowsHome && (name.Equals("TEMP", StringComparison.OrdinalIgnoreCase) || name.Equals("TMP", StringComparison.OrdinalIgnoreCase))
                ? DeviceActionPolicy.WindowsTemp(Model, windowsHome) : null;
        return name switch
        {
            "TMPDIR" => Model.IsMacOs ? DeviceActionPolicy.MacOsUserTemp : DeviceActionPolicy.PosixTemp,
            "TEMP" or "TMP" => DeviceActionPolicy.PosixTemp,
            _ => null,
        };
    }

    /// <summary>
    /// The folder a Windows folder variable names (<c>%NAME%</c>, <c>$env:NAME</c>), or null: the temp variables, and
    /// APPDATA, LOCALAPPDATA and PROGRAMDATA as <c>&lt;home&gt;\AppData\Roaming</c>, <c>&lt;home&gt;\AppData\Local</c> and
    /// <c>C:\ProgramData</c>, so a write to <c>%APPDATA%\…\Startup</c> is seen as one, and WINDIR, SYSTEMROOT, PROGRAMFILES,
    /// PROGRAMW6432 and PROGRAMFILES(X86) as the system folders.
    /// </summary>
    internal string? WindowsFolder(string name)
    {
        if (!Model.IsWindows) return null;
        if (TempFolder(name) is { } temp) return temp;
        if (!appDataVariables) return null;
        return name.ToUpperInvariant() switch
        {
            "APPDATA" when home is not null => Model.Combine(home, "AppData", "Roaming"),
            "LOCALAPPDATA" when home is not null => Model.Combine(home, "AppData", "Local"),
            "PROGRAMDATA" => @"C:\ProgramData",
            // The system folders: C: is assumed, which only matters for a write's kind, because any drive's Windows and
            // Program Files folders are system folders by name.
            "WINDIR" or "SYSTEMROOT" => @"C:\Windows",
            "PROGRAMFILES" or "PROGRAMW6432" => @"C:\Program Files",
            "PROGRAMFILES(X86)" => @"C:\Program Files (x86)",
            _ => null,
        };
    }
}

/// <summary>The rules that turn analysed actions into findings (device-protections.md "What asks").</summary>
internal sealed class DeviceRules
{
    private readonly DevicePathModel _model;
    private readonly string? _home;
    private readonly IReadOnlyList<string> _approved;

    internal DeviceRules(DeviceActionRequest request)
        : this(request.Os, request.Home, request.WorkingDirectory, request.ApprovedFolders, request.Command)
    {
    }

    internal DeviceRules(string os, string? home, string? workingDirectory, IReadOnlyList<string> approvedFolders, string? command = null)
    {
        _model = DevicePathModel.For(os);
        _home = home is null ? null : _model.NormalizeAbsolute(home);
        if (_home is not null && _model.IsRoot(_home)) _home = null; // a root home would make every path critical
        var directory = workingDirectory is null ? null : _model.NormalizeAbsolute(workingDirectory);
        Paths = new(_model, _home, directory,
            tempVariables: directory is not null && command is not null && !DeviceShellAnalysis.MayChangeTempVariables(command, _model.IsWindows),
            homeVariables: command is null || !DeviceShellAnalysis.MayChangeHomeVariables(command, _model.IsWindows),
            appDataVariables: directory is not null && command is not null && !DeviceShellAnalysis.MayChangeAppDataVariables(command));
        // A folder that may not be approved (a system folder, say) never makes deletes inside it free.
        _approved = approvedFolders.Select(_model.NormalizeAbsolute).OfType<string>().Where(IsApprovable).ToArray();
    }

    internal DevicePathContext Paths { get; }

    internal DeviceActionFinding Catastrophic(string reason, string subject) =>
        new(DeviceActionKind.Catastrophic, reason, subject.Length == 0 ? [] : [DeviceActionPolicy.Display(subject)], []);

    internal void Delete(DeviceDelete delete, List<DeviceActionFinding> findings)
    {
        var target = delete.Target;
        if (delete.UnreadableShell is var (shell, command))
        {
            var text = DeviceActionPolicy.Display(target.Display);
            findings.Add(new(DeviceActionKind.DeleteOutsideFolders,
                $"Runs a {shell} command that can't be checked before it runs, and it mentions {command}, so it may delete files outside this device's approved folders.",
                [text], []));
            return;
        }
        if (target.Paths.Count == 0)
        {
            var text = DeviceActionPolicy.Display(target.Display);
            findings.Add(new(DeviceActionKind.DeleteOutsideFolders,
                $"Deletes {text}, a path that can't be known before the command runs, so it may be outside this device's approved folders.",
                [text], []));
            return;
        }
        foreach (var path in target.Paths)
        {
            if (CriticalDescription(path) is { } critical)
            {
                findings.Add(new(DeviceActionKind.Catastrophic, target.Glob
                    ? $"Deletes everything matching {DeviceActionPolicy.Display(target.Display)} in {path}, which is {critical}."
                    : $"Deletes {path}, which is {critical}.", [path], []));
                continue;
            }
            if (_approved.Any(folder => _model.IsWithin(path, folder))) continue;
            findings.Add(new(DeviceActionKind.DeleteOutsideFolders,
                $"Deletes {(target.Glob ? "files in " : "")}{path}, which is outside this device's approved folders.",
                [path], FolderChoices(path, delete.FolderItself || target.Glob)));
        }
    }

    internal void PermissionChange(DeviceTarget target, List<DeviceActionFinding> findings)
    {
        if (target.Paths.Count == 0)
        {
            var text = DeviceActionPolicy.Display(target.Display);
            findings.Add(new(DeviceActionKind.Catastrophic,
                $"Changes permissions or ownership recursively on {text}, a path that can't be known before the command runs.", [text], []));
            return;
        }
        foreach (var path in target.Paths)
            if (CriticalDescription(path) is { } critical)
                findings.Add(new(DeviceActionKind.Catastrophic,
                    $"Changes permissions or ownership of everything under {path}, which is {critical}.", [path], []));
    }

    internal void Write(string path, string verb, List<DeviceActionFinding> findings)
    {
        if (CodeRunningDescription(path) is { } runsCode)
            findings.Add(new(DeviceActionKind.ProtectedPath, $"{verb} {path}, {runsCode}.", [path], []));
        else if (SystemFolder(path) is { } system)
            findings.Add(new(DeviceActionKind.ProtectedPath, $"{verb} {path}, which is inside the system folder {system}.", [path], []));
    }

    /// <summary>Why deleting (or recursively changing) this path is catastrophic, or null.</summary>
    internal string? CriticalDescription(string path)
    {
        if (_model.IsRoot(path))
            return !_model.IsWindows ? "the filesystem root" : path.StartsWith(@"\\", StringComparison.Ordinal) ? "a network share's root" : "a drive root";
        if (_home is not null)
        {
            if (SameLocation(path, _home)) return "the home folder";
            if (_model.IsWithin(_home, path, _model.ProtectedComparison) || ContainsByShortName(path, _home)) return "a folder that contains the home folder";
        }
        var components = _model.ComponentsOf(path);
        if (_model.IsWindows)
        {
            if (path.StartsWith(@"\\", StringComparison.Ordinal) || components.Length != 1) return null;
            return WindowsTopLevel.Any(name => _model.NamesComponent(components[0], name))
                   || components[0].StartsWith("Program Files", StringComparison.OrdinalIgnoreCase)
                ? "a top-level system folder" : null;
        }
        if (components.Length == 1 && (PosixTopLevel.Any(name => components[0].Equals(name, _model.ProtectedComparison))
                                       || components[0].StartsWith("lib", _model.ProtectedComparison)))
            return "a top-level system folder";
        if (_model.IsMacOs && components.Length is 1 or 2 && components[0].Equals("private", _model.ProtectedComparison)
            && (components.Length == 1 || components[1].Equals("etc", _model.ProtectedComparison) || components[1].Equals("var", _model.ProtectedComparison)))
            return "a top-level system folder";
        if (IsMountPoint(components)) return "a mount point";
        return null;
    }

    private bool SameLocation(string path, string expected)
    {
        if (path.Equals(expected, _model.ProtectedComparison)) return true;
        if (!_model.IsWindows) return false;
        var written = _model.ComponentsOf(path);
        var actual = _model.ComponentsOf(expected);
        return written.Length == actual.Length && _model.Root(path).Equals(_model.Root(expected), StringComparison.OrdinalIgnoreCase)
            && written.Zip(actual).All(pair => _model.NamesComponent(pair.First, pair.Second));
    }

    // C:\Users\ANNSMI~1 or C:\PROGRA~1 style ancestors of the home folder.
    private bool ContainsByShortName(string path, string home)
    {
        if (!_model.IsWindows) return false;
        var written = _model.ComponentsOf(path);
        var actual = _model.ComponentsOf(home);
        return written.Length < actual.Length && _model.Root(path).Equals(_model.Root(home), StringComparison.OrdinalIgnoreCase)
            && written.Zip(actual).All(pair => _model.NamesComponent(pair.First, pair.Second));
    }

    private bool IsMountPoint(string[] components)
    {
        bool Is(int index, string name) => components[index].Equals(name, _model.ProtectedComparison);
        return components.Length switch
        {
            1 => Is(0, "mnt") || Is(0, "media") || Is(0, "Volumes"),
            2 => Is(0, "mnt") || Is(0, "media") || Is(0, "Volumes") || (Is(0, "run") && Is(1, "media")),
            3 => Is(0, "media") || (Is(0, "run") && Is(1, "media")),
            4 => Is(0, "run") && Is(1, "media"),
            _ => false,
        };
    }

    private static readonly string[] WindowsTopLevel = ["Windows", "ProgramData", "Users", "Program Files", "Program Files (x86)"];

    private static readonly string[] PosixTopLevel =
        ["bin", "boot", "dev", "etc", "opt", "proc", "root", "sbin", "sys", "usr", "var", "System", "Library", "Applications", "Users"];

    // Writes into these run freely: the OS temporary folders under /var and /private/var, and the
    // pseudo-devices commands write to routinely (> /dev/null).
    private static readonly string[] PosixWritableSystemFolders = ["/var/tmp", "/private/var/folders", "/dev/fd", "/dev/pts", "/dev/shm"];
    private static readonly string[] PosixWritableDevices =
        ["/dev/null", "/dev/zero", "/dev/full", "/dev/random", "/dev/urandom", "/dev/stdin", "/dev/stdout", "/dev/stderr", "/dev/tty"];

    private static readonly string[] PosixSystemFolders =
        ["bin", "boot", "dev", "etc", "opt", "proc", "root", "sbin", "sys", "usr", "var", "System", "Library", "Applications"];

    /// <summary>The system folder a write lands in, or null. Roots, Users and homes are not system folders for writes.</summary>
    internal string? SystemFolder(string path)
    {
        var components = _model.ComponentsOf(path);
        if (components.Length == 0) return null;
        var root = _model.Root(path);
        if (_model.IsWindows)
        {
            if (path.StartsWith(@"\\", StringComparison.Ordinal)) return null;
            var first = components[0];
            return first.StartsWith("Program Files", StringComparison.OrdinalIgnoreCase)
                   || new[] { "Windows", "ProgramData", "Program Files", "Program Files (x86)" }.Any(name => _model.NamesComponent(first, name))
                ? root + first : null;
        }
        if (PosixWritableDevices.Any(device => path.Equals(device, StringComparison.Ordinal))
            || PosixWritableSystemFolders.Any(folder => _model.IsWithin(path, folder))) return null;
        if (PosixSystemFolders.Any(name => components[0].Equals(name, _model.ProtectedComparison))
            || components[0].StartsWith("lib", _model.ProtectedComparison))
            return "/" + components[0];
        if (_model.IsMacOs && components.Length >= 2 && components[0].Equals("private", _model.ProtectedComparison)
            && (components[1].Equals("etc", _model.ProtectedComparison) || components[1].Equals("var", _model.ProtectedComparison)))
            return "/private/" + components[1];
        return null;
    }

    private static readonly string[] StartupFileNames = [".bashrc", ".bash_profile", ".profile", ".zshrc", ".zprofile", "config.fish"];
    private static readonly string[] ToolConfigFileNames = [".gitconfig", ".npmrc", ".pypirc"];
    private static readonly string[] HyprlandFileNames = ["hyprland.lua", "hyprland.conf"];

    /// <summary>Why a write to this path can run code later, or null.</summary>
    internal string? CodeRunningDescription(string path)
    {
        var components = _model.ComponentsOf(path);
        if (components.Length == 0) return null;
        var name = components[^1];
        if (StartupFileNames.Any(file => name.Equals(file, _model.ProtectedComparison)))
            return "a shell startup file that runs commands later";
        if (name.Equals("profile.ps1", StringComparison.OrdinalIgnoreCase) || name.EndsWith("_profile.ps1", StringComparison.OrdinalIgnoreCase))
            return "a PowerShell profile that runs commands later";
        if (ToolConfigFileNames.Any(file => name.Equals(file, _model.ProtectedComparison)))
            return "a tool configuration file that can run commands later";
        // Anywhere, like the shell files: the settings folder can lie elsewhere (XDG_CONFIG_HOME), or be a link into a
        // folder of dotfiles.
        if (!_model.IsWindows && (HyprlandFileNames.Contains(name, StringComparer.Ordinal)
            || (name == "config" && components.Length > 1 && components[^2] is "sway" or ".sway" or "i3" or ".i3")))
            return "a desktop configuration file whose programs run at sign-in";
        if (_model.IsWindows && components.Length >= 4 && components[1].Equals("System32", StringComparison.OrdinalIgnoreCase)
            && components[2].Equals("Tasks", StringComparison.OrdinalIgnoreCase) && _model.NamesComponent(components[0], "Windows"))
            return "a scheduled task that runs commands later";
        foreach (var (folder, description) in CodeRunningFolders())
            if (_model.IsWithin(path, folder, _model.ProtectedComparison)) return description;
        return null;
    }

    private IEnumerable<(string Folder, string Description)> CodeRunningFolders()
    {
        if (_model.IsWindows)
        {
            if (_home is not null)
            {
                yield return (_model.Combine(_home, "AppData", "Roaming", "Microsoft", "Windows", "Start Menu", "Programs", "Startup"),
                    "the Windows Startup folder, whose programs run at sign-in");
                yield return (_model.Combine(_home, "AppData", "Local", "Harness Companion"), "the Harness companion's own data folder");
                yield return (_model.Combine(_home, "AppData", "Local", "Programs", "Harness Companion"), "the Harness companion's installation folder");
                yield return (_model.Combine(_home, ".ssh"), "the SSH folder, whose keys and configuration control sign-ins");
            }
            yield break;
        }
        if (_home is not null)
        {
            yield return (_model.Combine(_home, ".ssh"), "the SSH folder, whose keys and configuration control sign-ins");
            yield return (_model.Combine(_home, ".config", "autostart"), "the autostart folder, whose programs run at sign-in");
            yield return (_model.Combine(_home, ".config", "systemd", "user"), "the user's systemd folder, whose services run later");
            yield return (_model.Combine(_home, ".config", "hypr"), "the Hyprland settings folder, whose programs run at sign-in");
            yield return (_model.Combine(_home, ".config", "sway"), "the Sway settings folder, whose programs run at sign-in");
            yield return (_model.Combine(_home, ".local", "share", "harness-companion"), "the Harness companion's own folder");
            if (_model.IsMacOs)
                yield return (_model.Combine(_home, "Library", "LaunchAgents"), "the LaunchAgents folder, whose programs run at sign-in");
        }
        if (_model.IsMacOs)
            yield return ("/Library/LaunchDaemons", "the LaunchDaemons folder, whose programs run at startup");
    }

    /// <summary>
    /// The folders a user may approve for a delete target: its ancestors, shallowest first, and the
    /// target itself when it is a folder being deleted; never a root, the home folder, one of its
    /// ancestors or a system folder.
    /// </summary>
    internal IReadOnlyList<string> FolderChoices(string path, bool folderItself)
    {
        var candidates = _model.Ancestors(path).ToList();
        if (folderItself) candidates.Add(path);
        return candidates.Where(IsApprovable).ToArray();
    }

    /// <summary>
    /// Whether a normalised folder may be approved for free deletes: never a root, the home folder or
    /// its ancestors, a critical or system folder or anything inside one (the OS temporary folders
    /// excepted), a protected location that runs code later or anything inside one, or a folder that
    /// contains such a location (approving ~/.config would free deletes in ~/.config/autostart).
    /// </summary>
    internal bool IsApprovable(string folder)
    {
        if (_model.IsRoot(folder) || CriticalDescription(folder) is not null || SystemFolder(folder) is not null
            || CodeRunningDescription(folder) is not null) return false;
        if (_home is not null && ContainsByShortName(folder, _home)) return false;
        return !CodeRunningFolders().Any(location => _model.IsWithin(location.Folder, folder, _model.ProtectedComparison))
               && !CriticalAncestorOf(folder);
    }

    // A mount point or system folder below this folder (approving /media would free /media/usb).
    private bool CriticalAncestorOf(string folder) =>
        !_model.IsWindows && _model.ComponentsOf(folder) is ["run"] or ["run", "media"] or ["media", _] or ["run", "media", _];
}
