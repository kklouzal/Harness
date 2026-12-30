using System.Text;
using System.Text.RegularExpressions;

/// <summary>
/// One argument as the program receives it. <see cref="Text"/> is null when it is only known at run
/// time (a variable, substitution or input); <see cref="Glob"/> is the index of its first wildcard, or -1.
/// <see cref="Alternatives"/> are the other values it may have when it runs (a temp variable that may be unset).
/// </summary>
internal readonly record struct DeviceArg(string? Text, int Glob, string Source, bool FromInput = false,
    IReadOnlyList<DeviceArg>? Alternatives = null)
{
    internal static DeviceArg Literal(string text) => new(text, -1, text);
}

/// <summary>A path an action applies to: the resolved device paths, or none when it cannot be resolved.</summary>
/// <param name="Glob">The paths are the folders a wildcard expands in (the base before the first wildcard).</param>
internal sealed record DeviceTarget(string Display, IReadOnlyList<string> Paths, bool Glob);

/// <param name="FolderItself">The target is a folder being deleted, so it may itself be offered for approval.</param>
/// <param name="UnreadableShell">For a command that could not be read: the shell, and the delete command it mentions.</param>
internal sealed record DeviceDelete(DeviceTarget Target, bool FolderItself, (string Shell, string Command)? UnreadableShell = null);

internal sealed record DeviceCatastrophe(string Reason, string Subject);

internal enum DeviceShellFamily { Bash, PowerShell, WindowsPowerShell, Cmd, Unreadable }

/// <summary>
/// The directories a command's later parts may run in. Exact while every directory change is
/// followed only by <c>&amp;&amp;</c> (a failed change stops the rest); otherwise every directory
/// the text may have changed to, so a failed <c>cd</c> cannot hide the directory it left.
/// </summary>
internal sealed class DeviceCwd
{
    private const int MaxDirectories = 8;
    private readonly List<string> _all = [];
    private bool _exact;
    private string? _current;
    private bool _unknown;

    internal DeviceCwd(IReadOnlyList<string>? start, bool exact)
    {
        if (start is null || start.Count == 0) _unknown = true;
        else _all.AddRange(start.Distinct(StringComparer.Ordinal));
        // An unknown start is still exact: an absolute cd joined by && makes the rest known.
        _exact = exact && _all.Count <= 1;
        _current = _exact ? _all.FirstOrDefault() : null;
    }

    /// <summary>Where a relative path resolves now; null when the directory is unknown.</summary>
    internal IReadOnlyList<string>? Current => _exact ? (_current is null ? null : [_current]) : _unknown ? null : _all.ToArray();

    /// <summary>Every directory the command may run in; null when one is unknown.</summary>
    internal IReadOnlyList<string>? Everything => _unknown ? null : _all.ToArray();

    /// <summary>Applies a directory change; <paramref name="resolve"/> maps a directory (null: unknown) to the new one.</summary>
    internal void Change(Func<string?, string?> resolve)
    {
        if (_exact)
        {
            _current = resolve(_current);
            if (_current is null) _unknown = true;
            else Add(_current);
            return;
        }
        if (_unknown)
        {
            if (resolve(null) is { } absolute) Add(absolute);
            return;
        }
        foreach (var directory in _all.ToArray())
        {
            if (resolve(directory) is not { } next)
            {
                _unknown = true;
                return;
            }
            Add(next);
        }
    }

    /// <summary>A change back to an earlier directory (cd -, popd): any directory seen so far.</summary>
    internal void Widen() => _exact = false;

    /// <summary>A change to a directory only known at run time.</summary>
    internal void Lose()
    {
        _unknown = true;
        _current = null;
    }

    private void Add(string directory)
    {
        if (_all.Contains(directory, StringComparer.Ordinal)) return;
        if (_all.Count >= MaxDirectories) _unknown = true;
        else _all.Add(directory);
    }
}

/// <summary>
/// Reads a device command for the device protections: the deletes, catastrophic commands, recursive
/// permission changes and shell writes it contains, with targets resolved against the device's paths.
/// Bash-family text goes through <see cref="BashCommandAnalyzer"/>; PowerShell and cmd through
/// conservative lexers; fish and unknown shells are unreadable and are only scanned for command names.
/// </summary>
/// <param name="aliases">Aliases defined before this command: by earlier lines of its terminal.</param>
internal sealed partial class DeviceShellAnalysis(DevicePathContext paths, IBashParser? parser, IReadOnlyList<DeviceAlias>? aliases = null)
{
    /// <summary>Shells nested in shells (bash -c, cmd /c, pwsh -Command, iex) deeper than this ask.</summary>
    internal const int MaxDepth = 4;
    internal const int MaxCommandLength = 1024 * 1024;
    private const int MaxFacts = 512;
    private int _facts;
    private bool _factLimitReported;

    internal List<DeviceDelete> Deletes { get; } = [];
    internal List<DeviceCatastrophe> Catastrophes { get; } = [];
    /// <summary>Targets of recursive chmod, chown, icacls /t and takeown /r.</summary>
    internal List<DeviceTarget> PermissionChanges { get; } = [];
    /// <summary>Shell write targets: redirections, tee, Set-Content, Add-Content, Clear-Content, Out-File and Tee-Object.</summary>
    internal List<DeviceTarget> Writes { get; } = [];

    private DevicePathModel Model => paths.Model;

    internal void Analyze(string? shell, string command)
    {
        var (family, name) = Family(shell);
        if (command.Length > MaxCommandLength)
        {
            Catastrophe("The command is too long to check before it runs.", command);
            return;
        }
        // Control characters a line editor acts on (arrows, history, tab completion) or a shell takes literally: the text that
        // runs may differ from this one, so it is only scanned for command names.
        if (command.Any(character => char.IsControl(character) && character is not ('\t' or '\n' or '\r')))
        {
            Unreadable(command, name);
            return;
        }
        // In a terminal a Tab completes the word before it, so that word is not the one that runs.
        if (aliases is not null && command.Contains('\t')) Unreadable(command, name);
        Run(family, name, command, paths.WorkingDirectory is { } directory ? [directory] : null, 0);
        ExpandLaterAliases();
    }

    internal static (DeviceShellFamily Family, string Name) Family(string? shell)
    {
        if (string.IsNullOrWhiteSpace(shell)) return (DeviceShellFamily.Unreadable, "unknown shell");
        var name = NativeName(shell.Trim(), windows: true);
        return name switch
        {
            "bash" or "sh" or "zsh" or "dash" => (DeviceShellFamily.Bash, name),
            "pwsh" => (DeviceShellFamily.PowerShell, name),
            "powershell" => (DeviceShellFamily.WindowsPowerShell, name),
            "cmd" => (DeviceShellFamily.Cmd, name),
            _ => (DeviceShellFamily.Unreadable, name),
        };
    }

    private void Run(DeviceShellFamily family, string name, string code, IReadOnlyList<string>? cwd, int depth)
    {
        switch (family)
        {
            case DeviceShellFamily.Bash:
                AnalyzeBash(code, name, cwd, depth);
                break;
            case DeviceShellFamily.PowerShell or DeviceShellFamily.WindowsPowerShell:
                AnalyzePowerShell(code, family == DeviceShellFamily.WindowsPowerShell, cwd, depth);
                break;
            case DeviceShellFamily.Cmd:
                AnalyzeCmd(code, cwd, depth);
                break;
            default:
                Unreadable(code, name);
                break;
        }
    }

    /// <summary>Code another shell runs (bash -c, cmd /c, pwsh -Command, iex): analysed one level deeper.</summary>
    private void Nested(DeviceShellFamily family, string name, string code, IReadOnlyList<string>? cwd, int depth, string display)
    {
        if (depth + 1 > MaxDepth)
        {
            Catastrophe($"Nests shells more than {MaxDepth} levels deep, too deep to check before it runs.", display);
            return;
        }
        Run(family, name, code, cwd, depth + 1);
    }

    private bool Admit()
    {
        if (++_facts <= MaxFacts) return true;
        if (!_factLimitReported)
        {
            _factLimitReported = true;
            Catastrophes.Add(new($"The command has more than {MaxFacts} actions to check, too many to check before it runs.", ""));
        }
        return false;
    }

    private void Catastrophe(string reason, string subject)
    {
        if (Admit()) Catastrophes.Add(new(reason, subject));
    }

    private void Delete(DeviceTarget target, bool folderItself)
    {
        if (Admit()) Deletes.Add(new(target, folderItself));
    }

    private void Write(DeviceTarget target)
    {
        if (target.Paths.Count > 0 && Admit()) Writes.Add(target);
    }

    private void PermissionChange(DeviceTarget target)
    {
        if (Admit()) PermissionChanges.Add(target);
    }

    /// <summary>A program's name as the OS finds it: the last path component; on Windows case-folded and without its extension.</summary>
    internal static string NativeName(string raw, bool windows)
    {
        var slash = windows ? raw.LastIndexOfAny(['/', '\\']) : raw.LastIndexOf('/');
        var name = slash >= 0 ? raw[(slash + 1)..] : raw;
        if (!windows) return name;
        name = name.ToLowerInvariant();
        foreach (var extension in new[] { ".exe", ".com", ".bat", ".cmd" })
            if (name.Length > extension.Length && name.EndsWith(extension, StringComparison.Ordinal))
                return name[..^extension.Length];
        return name;
    }

    // ---- Targets ----

    /// <summary>The directory of a program started in <paramref name="folder"/>; unknown when that can't be resolved.</summary>
    private static DeviceCwd StartedIn(DeviceTarget? folder) => new(folder is { Glob: false } ? folder.Paths : null, exact: true);

    /// <summary>Resolves an argument against the directories a command may run in.</summary>
    private DeviceTarget Target(DeviceArg argument, IReadOnlyList<string>? directories, bool msys = false)
    {
        if (argument.Alternatives is { Count: > 0 } alternatives)
        {
            // Each value the argument may have is a target; one that cannot be resolved makes the whole one unresolved. An
            // empty one (rm "$TMPDIR" with it unset) names nothing.
            var targets = alternatives.Where(value => value.Text is not "" || value.Glob >= 0).Prepend(argument with { Alternatives = null })
                .Select(value => Target(value, directories, msys)).ToArray();
            var alternativeGlob = targets.Any(target => target.Glob);
            return targets.Any(target => target.Paths.Count == 0)
                ? new(argument.Source, [], alternativeGlob)
                : new(argument.Source, [.. targets.SelectMany(target => target.Paths).Distinct(StringComparer.Ordinal)], alternativeGlob);
        }
        if (argument.Text is not { } text)
            return new(argument.FromInput ? "the paths it receives on its input" : argument.Source, [], false);
        var written = text;
        if (msys)
        {
            if (MsysPath(written) is not { } mapped) return new(argument.Source, [], argument.Glob >= 0);
            written = mapped;
        }
        List<string> resolved = [];
        if (written.Length == 0)
        {
            if (directories is null) return new(argument.Source, [], argument.Glob >= 0);
            resolved.AddRange(directories);
        }
        else if (Model.Resolve(written, null) is { } absolute) resolved.Add(absolute);
        else if (directories is null) return new(argument.Source, [], argument.Glob >= 0);
        else
            foreach (var directory in directories)
            {
                if (Model.Resolve(written, directory) is not { } path) return new(argument.Source, [], argument.Glob >= 0);
                if (!resolved.Contains(path, StringComparer.Ordinal)) resolved.Add(path);
            }
        if (argument.Glob < 0) return new(argument.Source, resolved, false);
        // A wildcard expands in the folder above its component, after .. is applied: ~/Harness/*/../../x is ~/x, not files in ~/Harness.
        var folders = new List<string>();
        var anyGlob = false;
        foreach (var path in resolved)
        {
            if (GlobFolder(path) is not var (folder, glob)) return new(argument.Source, [], true);
            anyGlob |= glob;
            if (!folders.Contains(folder, StringComparer.Ordinal)) folders.Add(folder);
        }
        return new(argument.Source, folders, anyGlob);
    }

    /// <summary>
    /// The folder a wildcard in a normalised path expands in: the path up to its first component with a wildcard character,
    /// or the path itself when a later <c>..</c> removed every such component; null for a wildcard in the root (a share name).
    /// </summary>
    private (string Folder, bool Glob)? GlobFolder(string path)
    {
        var root = Model.Root(path);
        if (root.AsSpan().IndexOfAny("*?[") >= 0) return null;
        var components = Model.ComponentsOf(path);
        var index = Array.FindIndex(components, component => component.AsSpan().IndexOfAny("*?[") >= 0);
        return index < 0 ? (path, false) : (Model.Combine(root, components[..index]), true);
    }

    /// <summary>
    /// Bash on Windows (Git Bash, WSL's bash.exe) names drives /c/… or /mnt/c/…; any other absolute
    /// POSIX path there lives inside that installation and cannot be resolved on the server.
    /// </summary>
    private static string? MsysPath(string path)
    {
        if (!path.StartsWith('/')) return path;
        var match = MsysDrive().Match(path);
        return match.Success ? match.Groups["drive"].Value.ToUpperInvariant() + @":\" + match.Groups["rest"].Value.TrimStart('/') : null;
    }

    [GeneratedRegex(@"^/(?:mnt/)?(?<drive>[A-Za-z])(?:/(?<rest>.*))?$", RegexOptions.CultureInvariant)]
    private static partial Regex MsysDrive();

    // ---- Bash, sh, zsh, dash ----

    private static readonly HashSet<string> BashParseFailures = new(StringComparer.Ordinal)
    {
        "unparsed shell text", "syntax error", "command after a redirect", "analysis size limit", "parser unavailable"
    };

    /// <summary>
    /// Opaque constructs that only hide scripts, programs or git configuration: running a script or
    /// program is outside the device protections (docs: "Out of scope").
    /// </summary>
    private static bool IgnoredBashConstruct(string construct) =>
        construct is "shell startup file variable" or "git alias defined in the command" or "script path computed at run time"
            or "script count limit"
        || construct.EndsWith(" without a workspace", StringComparison.Ordinal)
        || construct.EndsWith(" after a change to a run-time directory", StringComparison.Ordinal)
        || construct.EndsWith(" path computed at run time", StringComparison.Ordinal)
        || construct.EndsWith(" outside the workspace", StringComparison.Ordinal)
        || construct.EndsWith(" reading commands from a file", StringComparison.Ordinal)
        || construct.EndsWith(" created by the same command", StringComparison.Ordinal)
        || construct.EndsWith(" not found", StringComparison.Ordinal)
        || construct.EndsWith(" too large to inspect", StringComparison.Ordinal)
        || construct.EndsWith(" unreadable", StringComparison.Ordinal);

    private void AnalyzeBash(string code, string shell, IReadOnlyList<string>? start, int depth)
    {
        if (parser is null)
        {
            Unreadable(code, shell);
            return;
        }
        // BashArgument expands brace lists itself: the values of one word are the alternatives of one target.
        var analysis = new BashCommandAnalyzer(parser, null, null, null, expandBraces: false).Analyze(code);
        var unparsed = false;
        foreach (var opaque in analysis.Opaque)
        {
            if (BashParseFailures.Contains(opaque.Construct)) unparsed = true;
            else if (!IgnoredBashConstruct(opaque.Construct))
                Catastrophe($"Runs shell code that can't be checked before it runs ({opaque.Construct}).", opaque.Source);
        }
        // Text the parser cannot read is scanned for command names instead, like an unknown shell.
        if (unparsed) Unreadable(code, shell);
        var msys = Model.IsWindows;
        var changes = analysis.Commands.Where(command => command.Argv.Count > 0 && BashName(command.Argv[0], reportUnknown: false) is "cd" or "pushd" or "popd").ToArray();
        var exact = changes.Length > 0 && changes.All(command => command.Origin == "command")
            && AndChainCommands(code) is { } chain && changes.All(command => chain.Contains(command.Source));
        var cwd = new DeviceCwd(start, exact);
        BashAliasAssignments(code, analysis, cwd, depth);
        var findStarts = new Dictionary<string, IReadOnlyList<DeviceArg>>(StringComparer.Ordinal);
        foreach (var invocation in analysis.Commands)
        {
            if (invocation.Argv.Count == 0) continue;
            AliasUse([.. invocation.Argv.Select(word => (word.Literal, ReferenceEquals(word, ShellWord.RuntimeArgument) ? RuntimeInput : word.Source))],
                cwd.Current, depth, invocation.Display);
            if (BashName(invocation.Argv[0], reportUnknown: true, invocation.Display) is not { } name) continue;
            var arguments = invocation.Argv.Skip(1).Select(BashArgument).ToArray();
            if (name is "cd" or "pushd" or "popd") BashDirectoryChange(name, arguments, cwd, msys);
            else if (name == "env" && EnvDirectory(arguments) is { } folder)
            {
                // Its command, which comes next, runs there; the ones after that stay here.
                cwd.Widen();
                BashDirectoryChange("cd", [DeviceArg.Literal("--"), folder], cwd, msys);
            }
            else Native(DeviceShellFamily.Bash, name, arguments, invocation.Display, invocation.Source, cwd, depth, findStarts);
        }
        foreach (var access in analysis.Paths)
            if ((access.Access & PathAccess.Write) != 0
                && (access.Construct.StartsWith("redirect", StringComparison.Ordinal) || access.Construct == "tee"))
                Write(Target(BashArgument(access.Path) with { Glob = -1 }, cwd.Everything, msys));
    }

    /// <summary>
    /// The commands of text that is one chain of simple commands joined by <c>&amp;&amp;</c> (so a
    /// failed directory change stops everything after it), bounded like invocation sources; else null.
    /// </summary>
    private HashSet<string>? AndChainCommands(string code)
    {
        var outcome = parser!.Parse(Encoding.UTF8.GetBytes(code));
        if (outcome.Tree is not { } tree || tree.HasSyntaxError(out _)) return null;
        var statements = tree.NamedChildren(tree.Root).Where(node => tree.Kind(node) != "comment").ToArray();
        var commands = new HashSet<string>(StringComparer.Ordinal);
        return statements.Length == 1 && Chain(statements[0]) ? commands : null;

        bool Chain(int node)
        {
            switch (tree.Kind(node))
            {
                case "command":
                    commands.Add(TextBounds.BoundDiagnostic(tree.Text(node), 500));
                    return true;
                case "redirected_statement":
                    return tree.ChildByField(node, "body") is { } body && tree.Kind(body) == "command" && Chain(body);
                case "list":
                    return tree.Children(node).Where(child => !tree.IsNamed(child)).All(child => tree.Text(child) == "&&")
                           && tree.NamedChildren(node).Where(child => tree.Kind(child) != "comment").All(Chain);
                default:
                    return false;
            }
        }
    }

    /// <summary>
    /// The program a Bash command word runs (its last path component), or null when it is only known
    /// at run time; such a word that could spell a recognised command is reported as unreadable.
    /// </summary>
    private string? BashName(ShellWord word, bool reportUnknown, string display = "")
    {
        var windows = Model.IsWindows;
        if (word.Literal is { } literal) return NativeName(literal, windows);
        var elements = word.CommandElements();
        var slash = Array.FindLastIndex(elements, element => element is { Kind: WordElementKind.Char, Char: '/' }
            || windows && element is { Kind: WordElementKind.Char, Char: '\\' });
        var basename = elements[(slash + 1)..];
        if (basename.Length > 0 && basename.All(element => element.Kind == WordElementKind.Char))
            return NativeName(new string(basename.Select(element => element.Char).ToArray()), windows);
        // A wholly computed name is already reported by the Bash analyser.
        if (reportUnknown && !word.IsFullyDynamic && !word.UnknownWordCount && RecognisedNames.Any(name => CouldName(basename, name, windows)))
            Catastrophe($"Runs a command whose name is only known when it runs ({word.Source}), so it can't be checked before it runs.", display);
        return null;
    }

    private static bool CouldName(WordElement[] word, string name, bool windows)
    {
        var subject = windows
            ? word.Select(element => element.Kind == WordElementKind.Char ? element with { Char = char.ToLowerInvariant(element.Char) } : element).ToArray()
            : word;
        var pattern = name.Select(character => new GlobElement(GlobElementKind.Char, character)).ToList();
        if (name == "mkfs") pattern.Add(new(GlobElementKind.AnyPath));
        return GlobMatcher.Match(pattern, subject, holesMayBeAnyText: true);
    }

    [GeneratedRegex(@"^""?\$(?:HOME|\{HOME\})(?![A-Za-z0-9_])", RegexOptions.CultureInvariant)]
    private static partial Regex BashHomeReference();

    // $TMPDIR, ${TMPDIR} or ${TMPDIR:-/fallback} (and TEMP, TMP) at the start of a word.
    [GeneratedRegex(@"^""?\$(?:\{(?<name>TMPDIR|TEMP|TMP)(?::-(?<fallback>/[A-Za-z0-9._/-]*))?\}|(?<name>TMPDIR|TEMP|TMP)(?![A-Za-z0-9_]))",
        RegexOptions.CultureInvariant)]
    private static partial Regex BashTempReference();

    // $XDG_CONFIG_HOME or ${XDG_CONFIG_HOME…} (and XDG_DATA_HOME) at the start of a word, whatever its fallback.
    [GeneratedRegex(@"^""?\$(?:\{(?<name>XDG_CONFIG_HOME|XDG_DATA_HOME)(?:\}|:?-)|(?<name>XDG_CONFIG_HOME|XDG_DATA_HOME)(?![A-Za-z0-9_]))", RegexOptions.CultureInvariant)]
    private static partial Regex BashXdgReference();

    // A temp variable's name as a word of its own: exact on POSIX, in any case on Windows, whose names ignore case.
    [GeneratedRegex(@"(?<![A-Za-z0-9_])(?:TMPDIR|TEMP|TMP)(?![A-Za-z0-9_])", RegexOptions.CultureInvariant)]
    private static partial Regex PosixTempName();

    [GeneratedRegex(@"(?<![A-Za-z0-9_])(?:TMPDIR|TEMP|TMP)(?![A-Za-z0-9_])", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex WindowsTempName();

    // The home variables: HOME (exact; Bash on Windows reads it too) and, on Windows, USERPROFILE in any case.
    [GeneratedRegex(@"(?<![A-Za-z0-9_])HOME(?![A-Za-z0-9_])", RegexOptions.CultureInvariant)]
    private static partial Regex PosixHomeName();

    [GeneratedRegex(@"(?<![A-Za-z0-9_])(?:HOME|(?i:USERPROFILE))(?![A-Za-z0-9_])", RegexOptions.CultureInvariant)]
    private static partial Regex WindowsHomeName();

    [GeneratedRegex(@"(?<![A-Za-z0-9_])(?:APPDATA|LOCALAPPDATA|PROGRAMDATA|WINDIR|SYSTEMROOT|PROGRAMFILES(?:\(X86\))?|PROGRAMW6432)(?![A-Za-z0-9_(])", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex WindowsAppDataName();

    // What follows a name that assigns it: =, +=, := (${NAME:=x}) and the other compound forms, but not ==.
    [GeneratedRegex(@"^\s*(?:[-+*/%:?]|\?\?)?=(?!=)", RegexOptions.CultureInvariant)]
    private static partial Regex AssignmentAfterName();

    /// <summary>
    /// Whether a command may set or change a standard temp variable before it reads one: true when any mention of
    /// TMPDIR, TEMP or TMP as a word is not a plain read ($NAME, ${NAME…}, $env:NAME, ${env:NAME} or %NAME%), or
    /// is followed by an assignment. Their values are then not trusted to be the OS temp folder.
    /// </summary>
    internal static bool MayChangeTempVariables(string command, bool windows) =>
        MayChange(command, windows ? WindowsTempName() : PosixTempName());

    /// <summary>
    /// Whether a command may set or change HOME or USERPROFILE (an assignment, export, read, <c>$env:USERPROFILE =</c>,
    /// <c>set USERPROFILE=</c>, …): the same test as <see cref="MayChangeTempVariables"/>. <c>~</c> and the home variables are then
    /// not trusted to be the device's home.
    /// </summary>
    internal static bool MayChangeHomeVariables(string command, bool windows) =>
        MayChange(command, windows ? WindowsHomeName() : PosixHomeName());

    // Any folder variable's name, or ~: whether a command may write through one (DeviceActionPolicy.Classify). Any case: it
    // only decides whether to look again.
    [GeneratedRegex(@"~|(?<![A-Za-z0-9_])(?:TMPDIR|TEMP|TMP|HOME|USERPROFILE|APPDATA|LOCALAPPDATA|PROGRAMDATA|WINDIR|SYSTEMROOT|PROGRAMFILES|PROGRAMW6432)",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex FolderVariableName();

    internal static bool MentionsFolderVariable(string command) => FolderVariableName().IsMatch(command);

    internal static bool MentionsXdgFolder(string command) =>
        command.Contains("XDG_CONFIG_HOME", StringComparison.Ordinal) || command.Contains("XDG_DATA_HOME", StringComparison.Ordinal);

    /// <summary>
    /// Whether an interactive Bash or zsh line uses history expansion, which runs text from the shell's history in its place:
    /// <c>!!</c>, <c>!-2</c>, <c>!rm</c>, <c>!?x</c>, <c>!#</c>, or <c>^old^new</c> at the start. As Bash reads it: a <c>!</c>
    /// outside single quotes and not after a backslash, unless a blank, <c>=</c>, <c>(</c> or <c>"</c> or the line's end follows
    /// it, or it is part of <c>$!</c>, <c>${!name}</c> or <c>[!…]</c>. Reading too much only asks.
    /// </summary>
    internal static bool UsesHistoryExpansion(string line)
    {
        if (line.StartsWith('^')) return true;
        var (single, quoted) = (false, false);
        for (var index = 0; index < line.Length; index++)
        {
            var character = line[index];
            if (single)
            {
                single = character != '\'';
                continue;
            }
            switch (character)
            {
                case '\\':
                    index++;
                    break;
                case '\'' when !quoted:
                    single = true;
                    break;
                case '"':
                    quoted = !quoted;
                    break;
                case '!':
                    {
                        var next = index + 1 < line.Length ? line[index + 1] : ' ';
                        if (next is ' ' or '\t' or '=' or '(' or '"') break;
                        var before = index > 0 ? line[index - 1] : ' ';
                        if (before == '$' || before == '[' && line.IndexOf(']', index) > index
                            || before == '{' && index > 1 && line[index - 2] == '$' && line.IndexOf('}', index) > index) break;
                        return true;
                    }
            }
        }
        return false;
    }

    /// <summary>Whether a command may set an app-data or system-folder variable: the same test as <see cref="MayChangeTempVariables"/>.</summary>
    internal static bool MayChangeAppDataVariables(string command) => MayChange(command, WindowsAppDataName());

    private static bool MayChange(string command, Regex names)
    {
        foreach (Match match in names.Matches(command))
        {
            var before = command.AsSpan(0, match.Index);
            var end = match.Index + match.Length;
            var read = before.EndsWith("$", StringComparison.Ordinal) || before.EndsWith("${", StringComparison.Ordinal)
                       || before.EndsWith("$env:", StringComparison.OrdinalIgnoreCase) || before.EndsWith("${env:", StringComparison.OrdinalIgnoreCase)
                       || before.EndsWith("%", StringComparison.Ordinal) && end < command.Length && command[end] == '%';
            if (!read || AssignmentAfterName().IsMatch(command.AsSpan(end))) return true;
        }
        return false;
    }

    /// <summary>Brace lists a word may expand to before they make it unresolved.</summary>
    private const int MaxBraceAlternatives = 32;

    /// <summary>
    /// A Bash word after quote removal, with brace lists expanded (each value an alternative) and <c>~</c> and <c>$HOME</c>
    /// expanded to the device's home.
    /// </summary>
    private DeviceArg BashArgument(ShellWord word)
    {
        if (ReferenceEquals(word, ShellWord.RuntimeArgument)) return new(null, -1, word.Source, FromInput: true);
        var value = word;
        if (word.Resolved is { } resolved)
        {
            if (resolved.Count != 1) return new(null, -1, word.Source);
            value = resolved[0];
        }
        if (value.UnknownWordCount) return new(null, -1, word.Source);
        // Bash expands {a,b} before every other expansion, so ~/Harness/{a,../../x} also names ~/x.
        if (BraceAlternatives([.. value.Parts]) is not { } words) return new(null, -1, word.Source);
        var values = words.Select(parts => BashValue(parts, value.Source, word.Source)).ToArray();
        if (values.Length == 1) return values[0];
        if (values.Any(argument => argument.Text is null)) return new(null, -1, word.Source);
        IReadOnlyList<DeviceArg> others = [.. values[0].Alternatives ?? [], .. values.Skip(1).SelectMany(argument =>
            (IEnumerable<DeviceArg>)[argument with { Alternatives = null }, .. argument.Alternatives ?? []])];
        return values[0] with { Alternatives = others };
    }

    /// <summary>
    /// Bash brace expansion of unquoted <c>{a,b}</c> lists, nested or not, over a word's parts; null past
    /// <see cref="MaxBraceAlternatives"/> values. Sequences (<c>{1..3}</c>) are run-time parts already.
    /// </summary>
    private static List<List<ShellWordPart>>? BraceAlternatives(List<ShellWordPart> parts)
    {
        var braces = parts.Where(part => !part.Quoted && !part.Dynamic).Sum(part => part.Text.Count(character => character == '{'));
        if (braces == 0) return [parts];
        if (braces > MaxBraceAlternatives) return null; // bounds the work and the recursion below
        var atoms = new List<ShellWordPart>();
        foreach (var part in parts)
        {
            if (part.Dynamic) atoms.Add(part);
            else atoms.AddRange(part.Text.Select(character => new ShellWordPart(character.ToString(), part.Quoted, false)));
        }
        if (Expand(atoms) is not { } expanded) return null;
        return [.. expanded.Select(Merge)];

        static List<List<ShellWordPart>>? Expand(List<ShellWordPart> atoms)
        {
            for (var open = 0; open < atoms.Count; open++)
            {
                if (!IsUnquoted(atoms[open], '{')) continue;
                var depth = 0;
                var commas = new List<int>();
                var close = -1;
                for (var index = open; index < atoms.Count && close < 0; index++)
                {
                    if (IsUnquoted(atoms[index], '{')) depth++;
                    else if (IsUnquoted(atoms[index], '}') && --depth == 0) close = index;
                    else if (depth == 1 && IsUnquoted(atoms[index], ',')) commas.Add(index);
                }
                if (close < 0 || commas.Count == 0) continue; // a literal brace
                var result = new List<List<ShellWordPart>>();
                var bounds = commas.Prepend(open).Append(close).ToArray();
                for (var option = 0; option + 1 < bounds.Length; option++)
                {
                    var middle = atoms[(bounds[option] + 1)..bounds[option + 1]];
                    if (Expand([.. middle, .. atoms[(close + 1)..]]) is not { } tails) return null;
                    foreach (var tail in tails)
                    {
                        if (result.Count >= MaxBraceAlternatives) return null;
                        result.Add([.. atoms[..open], .. tail]);
                    }
                }
                return result;
            }
            return [atoms];
        }

        static bool IsUnquoted(ShellWordPart atom, char character) => !atom.Quoted && !atom.Dynamic && atom.Text.Length == 1 && atom.Text[0] == character;

        static List<ShellWordPart> Merge(List<ShellWordPart> atoms)
        {
            var merged = new List<ShellWordPart>();
            foreach (var atom in atoms)
            {
                if (!atom.Dynamic && merged.Count > 0 && merged[^1] is { Dynamic: false } last && last.Quoted == atom.Quoted)
                    merged[^1] = last with { Text = last.Text + atom.Text };
                else merged.Add(atom);
            }
            return merged;
        }
    }

    /// <summary>One brace value of a Bash word, with <c>~</c>, <c>$HOME</c> and the temp variables expanded.</summary>
    private DeviceArg BashValue(List<ShellWordPart> parts, string valueSource, string source)
    {
        if (parts.Count > 0 && parts[0].Dynamic && BashHomeReference().IsMatch(valueSource))
        {
            if (paths.Home is null) return new(null, -1, source);
            parts[0] = new(paths.Home, true, false);
        }
        if (parts.Count > 0 && parts[0].Dynamic && !Model.IsWindows && BashXdgReference().Match(valueSource) is { Success: true } xdg
            && paths.XdgFolder(xdg.Groups["name"].Value) is { } xdgFolder)
            parts[0] = new(xdgFolder, true, false);
        // A temp variable that starts the word is the OS temp folder, or, as it may be unset, nothing (or its written
        // fallback): each value is checked, so "$TMPDIR"/* also reads as /* when it is unset. Not on Windows, where Bash
        // names its own temp folder.
        string? unset = null;
        if (parts.Count > 0 && parts[0].Dynamic && !Model.IsWindows && BashTempReference().Match(valueSource) is { Success: true } temp
            && paths.TempFolder(temp.Groups["name"].Value) is { } folder)
        {
            parts[0] = new(folder, true, false);
            unset = temp.Groups["fallback"].Success ? temp.Groups["fallback"].Value : "";
        }
        if (parts.Any(part => part.Dynamic)) return new(null, -1, source);
        if (parts.Count > 0 && !parts[0].Quoted && parts[0].Text.StartsWith('~'))
        {
            var first = parts[0].Text;
            var end = first.IndexOf('/');
            // ~user, ~+ and ~- name other directories; only a bare ~ is the device's home.
            if ((end < 0 ? first.Length : end) != 1 || paths.Home is null) return new(null, -1, source);
            parts[0] = new(first[1..], false, false);
            parts.Insert(0, new(paths.Home, true, false));
        }
        var (text, glob) = Joined(parts);
        if (unset is null) return new(text, glob, source);
        parts[0] = new(unset, true, false);
        var (other, otherGlob) = Joined(parts);
        return other == text ? new(text, glob, source) : new(text, glob, source, Alternatives: [new(other, otherGlob, source)]);

        static (string Text, int Glob) Joined(List<ShellWordPart> parts)
        {
            var text = new StringBuilder();
            var glob = -1;
            foreach (var part in parts)
            {
                if (glob < 0 && !part.Quoted && part.Text.AsSpan().IndexOfAny("*?[") is >= 0 and var index) glob = text.Length + index;
                text.Append(part.Text);
            }
            return (text.ToString(), glob);
        }
    }

    /// <summary>The directory <c>env -C DIR</c> (<c>--chdir</c>) runs its command in, or null without one.</summary>
    private static DeviceArg? EnvDirectory(DeviceArg[] arguments)
    {
        for (var index = 0; index < arguments.Length && arguments[index].Text is { } text && text != "--"; index++)
        {
            var next = index + 1 < arguments.Length ? arguments[index + 1] : (DeviceArg?)null;
            if (text.StartsWith("--", StringComparison.Ordinal))
            {
                // A long option may be shortened, and takes its value attached or as the next word.
                var equals = text.IndexOf('=');
                var option = equals < 0 ? text : text[..equals];
                if ("--chdir".StartsWith(option, StringComparison.Ordinal)) return equals < 0 ? next : DeviceArg.Literal(text[(equals + 1)..]);
                if (equals < 0 && ("--unset".StartsWith(option, StringComparison.Ordinal) || "--argv0".StartsWith(option, StringComparison.Ordinal))) index++;
            }
            else if (text.StartsWith('-'))
            {
                var valued = text.AsSpan(1).IndexOfAny('C', 'u', 'a') + 1;
                if (valued == 0) continue;
                if (text[valued] == 'C') return valued + 1 < text.Length ? DeviceArg.Literal(text[(valued + 1)..]) : next;
                if (valued + 1 == text.Length) index++;
            }
            else if (!text.Contains('=')) return null;
        }
        return null;
    }

    private void BashDirectoryChange(string name, IReadOnlyList<DeviceArg> arguments, DeviceCwd cwd, bool msys)
    {
        if (name == "popd")
        {
            cwd.Widen();
            return;
        }
        var operands = arguments.SkipWhile(argument => argument.Text is { Length: > 1 } text && text[0] == '-').ToArray();
        if (operands.Length == 0)
        {
            if (name != "cd") cwd.Widen();
            else if (paths.Home is { } home) cwd.Change(_ => home);
            else cwd.Lose(); // a home the command may have changed
            return;
        }
        // A directory that may be one of several (a temp variable that may be unset) is not followed.
        if (operands[0].Text is not { } target || operands[0].Alternatives is { Count: > 0 }) cwd.Lose();
        else if (target == "-" || target.StartsWith('+') || target.StartsWith('-')) cwd.Widen();
        else if ((msys ? MsysPath(target) : target) is not { } written) cwd.Lose();
        else cwd.Change(directory => Model.Resolve(written, directory));
    }

    // ---- Programs any shell can run ----

    private static readonly string[] DiskTools = ["wipefs", "fdisk", "parted", "sgdisk", "diskpart"];
    private static readonly string[] DiskCmdlets = ["format-volume", "clear-disk", "initialize-disk", "remove-partition"];
    private static readonly string[] BootTools = ["bcdedit", "bcdboot", "efibootmgr", "grub-install", "update-grub"];
    private static readonly string[] ElevationTools = ["sudo", "su", "doas", "pkexec", "runas", "gsudo"];
    private static readonly string[] PowerTools = ["shutdown", "reboot", "poweroff", "halt", "restart-computer", "stop-computer"];
    // macOS diskutil verbs that erase or repartition (diskutil reads its verbs in any case); apfs takes a second verb.
    private static readonly string[] DiskutilErasures = ["erasedisk", "erasevolume", "partitiondisk", "zerodisk", "randomdisk", "secureerase", "reformat"];
    private static readonly string[] DiskutilApfsErasures = ["deletecontainer", "deletevolume", "erasevolume"];
    private static readonly string[] DeleteNames = ["rm", "rmdir", "unlink", "shred", "remove-item", "ri", "del", "erase", "rd"];
    private static readonly string[] DeviceWritesAllowed = ["/dev/null", "/dev/zero", "/dev/full", "/dev/stdout", "/dev/stderr", "/dev/tty"];

    /// <summary>Names whose computed spelling makes a command unreadable.</summary>
    private static readonly string[] RecognisedNames =
    [
        .. DeleteNames, .. DiskTools, .. BootTools, .. ElevationTools, .. PowerTools, "mkfs", "format", "dd", "find", "chmod", "chown",
        "systemctl", "loginctl", "init", "telinit", "diskutil", "vssadmin", "wbadmin", "wmic", "cipher", "reg", "icacls", "takeown", "pwsh", "powershell",
        "cmd", "fish",
    ];

    /// <summary>Why running this program is catastrophic (device-protections.md "kind catastrophic"), or null.</summary>
    private string? CatastrophicReason(string name, IReadOnlyList<DeviceArg> arguments)
    {
        if (name.StartsWith("mkfs", StringComparison.Ordinal) || DiskTools.Contains(name) || DiskCmdlets.Contains(name)
            || (Model.IsWindows && name == "format"))
            return $"Runs {name}, which can erase disks or partitions.";
        if (BootTools.Contains(name)) return $"Runs {name}, which changes how the device starts up.";
        if (ElevationTools.Contains(name)) return $"Runs {name}, which runs commands with administrator rights.";
        if (PowerTools.Contains(name)) return $"Runs {name}, which shuts down or restarts the device.";
        var operandIndex = -1;
        for (var index = 0; index < arguments.Count && operandIndex < 0; index++)
            if (arguments[index].Text is not { Length: > 0 } text || text[0] is not ('-' or '/')) operandIndex = index;
        var subcommand = operandIndex < 0 ? null : arguments[operandIndex].Text?.ToLowerInvariant();
        switch (name)
        {
            case "systemctl" when subcommand is "poweroff" or "reboot" or "halt" or "kexec":
                return $"Runs systemctl {subcommand}, which shuts down or restarts the device.";
            case "systemctl" when subcommand is "isolate" or "start" && arguments.Skip(operandIndex + 1).Any(argument =>
                     argument.Text?.ToLowerInvariant() is "poweroff.target" or "reboot.target" or "halt.target" or "kexec.target"
                         or "poweroff" or "reboot" or "halt" or "kexec"):
                return $"Runs systemctl {subcommand} of a shutdown target, which shuts down or restarts the device.";
            case "loginctl" when subcommand is "poweroff" or "reboot" or "halt":
                return $"Runs loginctl {subcommand}, which shuts down or restarts the device.";
            case "init" or "telinit" when subcommand is "0" or "6":
                return $"Runs {name} {subcommand}, which shuts down or restarts the device.";
            case "diskutil" when DiskutilErasures.Contains(subcommand)
                                 || subcommand == "apfs" && operandIndex + 1 < arguments.Count
                                 && DiskutilApfsErasures.Contains(arguments[operandIndex + 1].Text?.ToLowerInvariant()):
                return $"Runs diskutil {(subcommand == "apfs" ? "apfs " + arguments[operandIndex + 1].Text : arguments[operandIndex].Text)}, which can erase disks or partitions.";
            case "dd":
                foreach (var argument in arguments)
                {
                    if (argument.Text is null && argument.Source.Contains("of=", StringComparison.Ordinal))
                        return "Runs dd writing to a file that can't be known before it runs, which could be a disk.";
                    if (argument.Text is { } text && text.StartsWith("of=", StringComparison.Ordinal)
                        && text[3..].StartsWith("/dev/", StringComparison.Ordinal) && !DeviceWritesAllowed.Contains(text[3..]))
                        return $"Runs dd writing to {text[3..]}, which can erase a disk.";
                }
                return null;
            case "vssadmin" or "wbadmin" when subcommand == "delete":
                return $"Runs {name} delete, which deletes the device's backups or restore points.";
            case "wmic" when arguments.Any(argument => argument.Text?.Equals("shadowcopy", StringComparison.OrdinalIgnoreCase) == true)
                             && arguments.Any(argument => argument.Text?.Equals("delete", StringComparison.OrdinalIgnoreCase) == true):
                return "Runs wmic shadowcopy delete, which deletes the device's restore points.";
            case "cipher" when arguments.Any(argument => argument.Text?.StartsWith("/w", StringComparison.OrdinalIgnoreCase) == true):
                return "Runs cipher /w, which wipes the free space on a disk.";
            case "reg" when subcommand == "delete":
                {
                    if (operandIndex + 1 >= arguments.Count) return null;
                    var key = arguments[operandIndex + 1];
                    if (key.Text is null) return "Runs reg delete on a registry key that can't be known before it runs.";
                    var root = key.Text.StartsWith(@"\\", StringComparison.Ordinal) && key.Text.IndexOf('\\', 2) is var machine and > 0
                        ? key.Text[(machine + 1)..] : key.Text;
                    root = root.Split('\\')[0].TrimEnd(':').ToUpperInvariant();
                    return root is "HKLM" or "HKCR" or "HKEY_LOCAL_MACHINE" or "HKEY_CLASSES_ROOT"
                        ? $"Deletes the registry key {key.Text}, which can stop Windows from working." : null;
                }
        }
        return null;
    }

    /// <summary>Programs any shell can run: deletes, catastrophic tools, permission changes and nested shells.</summary>
    /// <param name="findStarts">Bash only: start folders of find commands that run a command per file, by command source.</param>
    private void Native(DeviceShellFamily family, string name, IReadOnlyList<DeviceArg> arguments, string display, string source,
        DeviceCwd cwd, int depth, Dictionary<string, IReadOnlyList<DeviceArg>>? findStarts)
    {
        var windows = Model.IsWindows;
        var msys = family == DeviceShellFamily.Bash && windows;
        var posixTools = family == DeviceShellFamily.Bash || !windows;
        if (CatastrophicReason(name, arguments) is { } reason) Catastrophe(reason, display);
        switch (name)
        {
            case "rm" or "rmdir" or "unlink" or "shred":
                PosixRemove(name, arguments, source, cwd, msys, findStarts);
                break;
            case "find" when posixTools:
                Find(arguments, source, cwd, msys, findStarts);
                break;
            case "chmod" or "chown" when posixTools:
                PosixPermissions(name, arguments, cwd, msys);
                break;
            case "icacls" when windows:
                if (arguments.Any(argument => argument.Text?.Equals("/t", StringComparison.OrdinalIgnoreCase) == true)
                    && arguments.Where(argument => argument.Text?.StartsWith('/') != true).Take(1).ToArray() is [var path])
                    PermissionChange(Target(path, cwd.Current, msys));
                break;
            case "takeown" when windows:
                if (arguments.Any(argument => argument.Text?.Equals("/r", StringComparison.OrdinalIgnoreCase) == true))
                    for (var index = 0; index + 1 < arguments.Count; index++)
                        if (arguments[index].Text?.Equals("/f", StringComparison.OrdinalIgnoreCase) == true)
                            PermissionChange(Target(arguments[index + 1], cwd.Current, msys));
                break;
            case "pwsh" or "powershell":
                PowerShellCommandLine(name == "powershell", arguments, display, cwd, depth);
                break;
            case "cmd" when windows:
                CmdCommandLine(arguments, display, cwd, depth, fromCmd: family == DeviceShellFamily.Cmd);
                break;
            case "forfiles" when windows:
                ForFiles(arguments, display, cwd, depth);
                break;
            case "cp" or "mv" or "install" or "ln" when posixTools:
                PosixCopy(name, arguments, cwd, msys);
                break;
            case "tee" when posixTools && family != DeviceShellFamily.Bash: // the Bash analyser reports tee's files itself
                foreach (var file in arguments.Where(argument => argument.Text is not { Length: > 1 } text || text[0] != '-'))
                    Write(Target(file with { Glob = -1 }, cwd.Everything, msys));
                break;
            case "xcopy" or "robocopy" when windows:
                WindowsCopyProgram(name, arguments, cwd, msys);
                break;
            case "bash" or "sh" or "zsh" or "dash" when family != DeviceShellFamily.Bash:
                {
                    // The Bash analyser already follows bash -c inside Bash text.
                    for (var index = 0; index < arguments.Count; index++)
                    {
                        if (arguments[index].Text is not { Length: > 1 } option || option[0] != '-' || option == "--") return;
                        if (option.StartsWith("--", StringComparison.Ordinal) || !option.Contains('c')) continue;
                        if (index + 1 >= arguments.Count) return;
                        if (arguments[index + 1].Text is { } code) Nested(DeviceShellFamily.Bash, name, code, cwd.Current, depth, display);
                        else Catastrophe($"Runs {name} -c with code that can't be known before it runs.", display);
                        return;
                    }
                    break;
                }
            case "alias" when family == DeviceShellFamily.Bash:
                BashAliasDefinition(arguments, display, cwd, depth);
                break;
            case "set-alias" or "sal" or "new-alias" or "nal" when family is DeviceShellFamily.PowerShell or DeviceShellFamily.WindowsPowerShell:
                // The same for a PowerShell alias, which names one command: later uses of the alias are that command.
                if (arguments.Where(argument => argument.Text is null).Select(argument => argument.Source).FirstOrDefault() is { } computed)
                    Catastrophe($"Defines an alias of a command that is only known when it runs ({computed}), so its later uses can't be checked before they run.", display);
                Mention(string.Join(' ', arguments.Select(argument => argument.Text ?? "")), "PowerShell alias");
                PowerShellAliasDefinition(family, arguments, display);
                break;
            case "doskey" when windows:
                DoskeyDefinition(arguments, display);
                break;
            case "fish":
                for (var index = 0; index + 1 < arguments.Count; index++)
                    if (arguments[index].Text is "-c" or "--command")
                    {
                        if (arguments[index + 1].Text is { } code) Nested(DeviceShellFamily.Unreadable, "fish", code, cwd.Current, depth, display);
                        else Catastrophe("Runs fish -c with code that can't be known before it runs.", display);
                        return;
                    }
                break;
        }
    }

    private void PosixRemove(string name, IReadOnlyList<DeviceArg> arguments, string source, DeviceCwd cwd, bool msys,
        Dictionary<string, IReadOnlyList<DeviceArg>>? findStarts)
    {
        var recursive = false;
        var optionsEnded = false;
        for (var index = 0; index < arguments.Count; index++)
        {
            var argument = arguments[index];
            if (!optionsEnded && argument.Text == "--")
            {
                optionsEnded = true;
                continue;
            }
            if (!optionsEnded && argument.Text is { Length: > 1 } option && option[0] == '-')
            {
                if (option.StartsWith("--", StringComparison.Ordinal))
                    recursive |= option.Length > 4 && "--recursive".StartsWith(option, StringComparison.Ordinal);
                else
                    recursive |= option.AsSpan(1).IndexOfAny('r', 'R') >= 0;
                // shred -n N and -s N take a value.
                if (name == "shred" && option is "-n" or "-s" or "--iterations" or "--size" or "--random-source") index++;
                continue;
            }
            // An option word built at run time (-$FLAGS) is not a path.
            if (!optionsEnded && argument.Text is null && argument.Source.StartsWith('-')) continue;
            if (argument.Text?.Length == 0) continue;
            if (argument.FromInput && findStarts is not null && findStarts.TryGetValue(source, out var starts))
            {
                // find … -exec rm {}: the files are those find visits, under (and including) its start folders.
                foreach (var start in starts) Delete(Target(start, cwd.Current, msys), folderItself: true);
                continue;
            }
            Delete(Target(argument, cwd.Current, msys), folderItself: recursive || name == "rmdir");
        }
    }

    private void Find(IReadOnlyList<DeviceArg> arguments, string source, DeviceCwd cwd, bool msys,
        Dictionary<string, IReadOnlyList<DeviceArg>>? findStarts)
    {
        var starts = new List<DeviceArg>();
        var index = 0;
        for (; index < arguments.Count && arguments[index].Text is { } option && FindOption().Match(option) is { Success: true } match; index++)
        {
            if (!match.Groups["value"].Success) continue;
            if (++index < arguments.Count && option[^1] == 'f') starts.Add(arguments[index]);
        }
        var named = arguments.Skip(index).TakeWhile(argument => argument.Text is not { } text
            || !(text.Length > 1 && text[0] == '-' || text is "(" or "!" or ",")).ToArray();
        starts.AddRange(named);
        var expression = arguments.Skip(index + named.Length).ToArray();
        // GNU find can read its start folders from a file.
        if (expression.FirstOrDefault(argument => argument.Text == "-files0-from") is { Text: not null } file) starts.Add(file with { Text = null });
        if (starts.Count == 0) starts.Add(DeviceArg.Literal("."));
        if (expression.Any(argument => argument.Text == "-delete"))
            foreach (var start in starts) Delete(Target(start, cwd.Current, msys), folderItself: true);
        if (findStarts is not null && expression.Any(argument => argument.Text is "-exec" or "-execdir" or "-ok" or "-okdir"))
            findStarts[source] = starts;
    }

    // Options come before the start folders: GNU's -H, -L, -P, -Olevel and -D WORD, and BSD's -E, -X, -d, -s and -x, whose -f
    // names a start folder.
    [GeneratedRegex("^(?:--|-[HLPEXdsx]+|-O[0-9]*|(?<value>-D|-[HLPEXdsx]*f))$", RegexOptions.CultureInvariant)]
    private static partial Regex FindOption();

    private void PosixPermissions(string name, IReadOnlyList<DeviceArg> arguments, DeviceCwd cwd, bool msys)
    {
        // GNU chmod and chown also read options after their operands (chmod 755 -R /etc); only -- ends them.
        var ended = false;
        var options = new List<DeviceArg>();
        var words = new List<DeviceArg>();
        foreach (var argument in arguments)
        {
            if (!ended && argument.Text == "--") ended = true;
            else if (!ended && argument.Text is { Length: > 1 } text && text[0] == '-') options.Add(argument);
            else words.Add(argument);
        }
        var recursive = options.Any(argument => argument.Text is "--recursive"
            || argument.Text is { } text && !text.StartsWith("--", StringComparison.Ordinal) && text.Contains('R'));
        if (!recursive) return;
        // chmod -R -w PATH: a mode written as an option leaves every operand a path; so does --reference.
        var modeAsOption = options.Any(argument => argument.Text!.StartsWith("--reference", StringComparison.Ordinal)
            || name == "chmod" && ChmodOptionMode().IsMatch(argument.Text!));
        foreach (var operand in words.Skip(modeAsOption ? 0 : 1)) PermissionChange(Target(operand, cwd.Current, msys));
    }

    [GeneratedRegex(@"^-[rwxXst]+$", RegexOptions.CultureInvariant)]
    private static partial Regex ChmodOptionMode();

    // ---- Copies, moves, links and creates: writes to their destinations ----

    /// <summary>
    /// The files a copy, move or link writes: its destination and, when that is certainly a folder, each named source's name in
    /// it (<c>cp .bashrc ~</c> writes <c>~/.bashrc</c>). A destination that may be the new file itself (<c>cp ~/.bashrc
    /// ~/.bashrc.bak</c>) is only checked itself. A source whose name is a wildcard or only known at run time adds nothing more, and
    /// neither do the files inside a copied folder.
    /// </summary>
    /// <param name="destination">The destination; null for the working directory (<c>ln -s x</c>, <c>xcopy x</c>), which is not itself written.</param>
    /// <param name="written">The destination as written, to tell a folder from a file; null with a folder known to be one (<c>-t DIR</c>).</param>
    private void CopyWrites(DeviceTarget? destination, DeviceArg? written, IReadOnlyList<DeviceArg> sources, IReadOnlyList<string>? directories)
    {
        if (destination is not null) Write(destination);
        if (destination is not null && written is { } text && sources.Count < 2 && !IsFolder(text, destination, directories)) return;
        var folders = destination?.Paths ?? directories ?? [];
        foreach (var source in sources)
            if (SourceName(source) is { } name)
                Write(new(source.Source, [.. folders.Select(folder => Model.Resolve(name, folder)).OfType<string>()], false));
    }

    /// <summary>
    /// Whether a copy's destination is certainly a folder: written with a trailing separator, or the home folder, a working
    /// directory or a folder above one.
    /// </summary>
    private bool IsFolder(DeviceArg written, DeviceTarget destination, IReadOnlyList<string>? directories) =>
        written.Text is { Length: > 0 } text && (text[^1] == '/' || Model.IsWindows && text[^1] == '\\')
        || destination.Paths.Count > 0 && destination.Paths.All(path => paths.Home is { } home && Model.IsWithin(home, path)
            || directories?.Any(directory => Model.IsWithin(directory, path)) == true);

    /// <summary>The last component of a source as written, or null when it is a wildcard, unknown, <c>.</c> or <c>..</c>.</summary>
    private string? SourceName(DeviceArg source)
    {
        if (source.Text is not { } text) return null;
        var separators = Model.IsWindows ? new[] { '/', '\\', ':' } : ['/'];
        var trimmed = text.TrimEnd(separators);
        var start = trimmed.LastIndexOfAny(separators) + 1;
        if (source.Glob >= start) return null;
        var name = trimmed[start..];
        return name is "" or "." or ".." ? null : name;
    }

    /// <summary>
    /// cp, mv, install and ln (GNU and BSD): options anywhere before <c>--</c>; <c>-t DIR</c> names the destination folder,
    /// <c>-T</c> makes the last operand the destination itself, and <c>install -d</c> creates every operand.
    /// </summary>
    private void PosixCopy(string name, IReadOnlyList<DeviceArg> arguments, DeviceCwd cwd, bool msys)
    {
        var gnu = !Model.IsMacOs;
        // Short options that take a value: GNU -S SUFFIX and -t DIR, and install's -m, -o and -g; BSD install's -B, -f, -g, -m and -o.
        var valueOptions = name == "install" ? gnu ? "mogSt" : "Bfgmo" : gnu ? "St" : "";
        string[] longValueOptions = ["--target-directory", "--suffix", "--mode", "--owner", "--group", "--strip-program"];
        var ended = false;
        var itself = false;
        var directoriesOnly = false;
        DeviceArg? folder = null;
        var operands = new List<DeviceArg>();
        for (var index = 0; index < arguments.Count; index++)
        {
            var argument = arguments[index];
            if (!ended && argument.Text == "--")
            {
                ended = true;
                continue;
            }
            if (ended || argument.Text is not { Length: > 1 } option || option[0] != '-')
            {
                // An option word built at run time (-$FLAGS) is not a path.
                if (ended || argument.Text is not null || !argument.Source.StartsWith('-')) operands.Add(argument);
                continue;
            }
            if (option.StartsWith("--", StringComparison.Ordinal))
            {
                var equals = option.IndexOf('=');
                var written = equals < 0 ? option : option[..equals];
                if (written.Length < 4) continue;
                if (gnu && written.Length >= 6 && "--no-target-directory".StartsWith(written, StringComparison.Ordinal)) itself = true;
                if (longValueOptions.FirstOrDefault(value => value.StartsWith(written, StringComparison.Ordinal)) is not { } longOption) continue;
                DeviceArg? value = equals >= 0 ? argument with { Text = option[(equals + 1)..], Glob = -1 } : index + 1 < arguments.Count ? arguments[++index] : null;
                if (longOption == "--target-directory" && value is not null) folder = value;
                continue;
            }
            for (var at = 1; at < option.Length; at++)
            {
                var flag = option[at];
                if (gnu && flag == 'T') itself = true;
                if (name == "install" && flag == 'd') directoriesOnly = true;
                if (!valueOptions.Contains(flag)) continue;
                DeviceArg? value = at + 1 < option.Length ? argument with { Text = option[(at + 1)..], Glob = -1 } : index + 1 < arguments.Count ? arguments[++index] : null;
                if (flag == 't' && gnu && value is not null) folder = value;
                break;
            }
        }
        var directories = cwd.Everything;
        if (directoriesOnly)
            foreach (var operand in operands) Write(Target(operand with { Glob = -1 }, directories, msys));
        else if (folder is { } target) CopyWrites(Target(target with { Glob = -1 }, directories, msys), null, operands, directories);
        else if (operands.Count >= 2)
        {
            var destination = Target(operands[^1] with { Glob = -1 }, directories, msys);
            if (itself) Write(destination);
            else CopyWrites(destination, operands[^1], operands[..^1], directories);
        }
        else if (operands.Count == 1 && name == "ln") CopyWrites(null, null, operands, directories); // ln -s TARGET links it here
    }

    /// <summary>
    /// xcopy SOURCE [DESTINATION] and robocopy SOURCE DESTINATION [FILE…]: options start with /. xcopy copies into the working
    /// directory without a destination; robocopy copies the source folder's files (or the named ones) into the destination.
    /// </summary>
    private void WindowsCopyProgram(string name, IReadOnlyList<DeviceArg> arguments, DeviceCwd cwd, bool msys)
    {
        var directories = cwd.Everything;
        if (name == "xcopy")
        {
            var operands = arguments.Where(argument => argument.Text?.StartsWith('/') != true).ToArray();
            if (operands.Length == 0) return;
            CopyWrites(operands.Length > 1 ? Target(operands[1] with { Glob = -1 }, directories, msys) : null, operands.Length > 1 ? operands[1] : null,
                operands[..1], directories);
            return;
        }
        var positional = arguments.TakeWhile(argument => argument.Text?.StartsWith('/') != true).ToArray();
        if (positional.Length >= 2) CopyWrites(Target(positional[1] with { Glob = -1 }, directories, msys), null, positional[2..], directories);
    }

    // ---- Unreadable shells (fish, unknown) and text a parser cannot read ----

    [GeneratedRegex(@"[^\s\p{Cc}'""`;|&(){}\[\]<>,$]+", RegexOptions.CultureInvariant)]
    private static partial Regex MentionToken();

    [GeneratedRegex(@"\[\s*(?:(?:System\s*\.\s*)?IO\s*\.\s*)?(?<type>File|Directory)\s*\]\s*::\s*Delete\s*\(", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex StaticDeleteCall();

    // A .Delete(…) method call on an object (FileInfo, DirectoryInfo or any other), not a static ::Delete.
    [GeneratedRegex(@"\.\s*Delete\s*\(", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex InstanceDeleteCall();

    // PowerShell code built from text: [scriptblock]::Create(…) and $ExecutionContext.InvokeCommand.NewScriptBlock(…) or InvokeScript(…).
    [GeneratedRegex(@"\[\s*(?:(?:System\s*\.\s*)?Management\s*\.\s*Automation\s*\.\s*)?ScriptBlock\s*\]\s*::\s*Create\s*\(|\.\s*InvokeCommand\s*\.\s*(?:NewScriptBlock|InvokeScript)\s*\(",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex ScriptBlockCreation();

    /// <summary>
    /// Text whose commands cannot be read asks only when it mentions a recognised delete or catastrophic
    /// command as a word (device-protections.md "Analysers").
    /// </summary>
    private void Mention(string code, string shell)
    {
        var tokens = MentionToken().Matches(code).Select(match => match.Value).ToArray();
        string? deletes = null;
        var display = code;
        for (var index = 0; index < tokens.Length; index++)
        {
            var name = NativeName(tokens[index], windows: true);
            var following = tokens.Skip(index + 1).Take(16).Select(DeviceArg.Literal).ToArray();
            if (DeleteNames.Contains(name) || name == "-delete") deletes ??= tokens[index];
            if (CatastrophicReason(name, following) is { } reason) Catastrophe(reason, display);
            else if (name is "eval" or "iex" or "invoke-expression")
                Catastrophe($"Runs code built when the command runs ({tokens[index]}), which can't be checked before it runs.", display);
            else if (name is "pwsh" or "powershell" && following.Any(argument => IsEncodedOption(argument.Text!)))
                Catastrophe("Runs PowerShell from an encoded command, which can't be read before it runs.", display);
            else if (name is "start-process" or "saps" or "start"
                     && following.Any(argument => argument.Text!.Equals("runas", StringComparison.OrdinalIgnoreCase)))
                Catastrophe("Starts a program with administrator rights (Start-Process -Verb RunAs).", display);
            else if ((name is "chmod" or "chown" && following.Any(argument => argument.Text is "-R" or "--recursive"))
                     || (name == "icacls" && following.Any(argument => argument.Text!.Equals("/t", StringComparison.OrdinalIgnoreCase)))
                     || (name == "takeown" && following.Any(argument => argument.Text!.Equals("/r", StringComparison.OrdinalIgnoreCase))))
                PermissionChange(new(display, [], false));
        }
        if (StaticDeleteCall().Match(code) is { Success: true } call) deletes ??= call.Value.TrimEnd('(', ' ');
        if (InstanceDeleteCall().IsMatch(code)) deletes ??= ".Delete()";
        if (ScriptBlockCreation().Match(code) is { Success: true } creation)
            Catastrophe($"Runs PowerShell code built when the command runs ({creation.Value.TrimEnd('(', ' ')}), which can't be checked before it runs.", display);
        if (deletes is not null && Admit())
            Deletes.Add(new(new(display, [], false), FolderItself: false, (shell, deletes)));
        MentionAliases(tokens, display);
    }

    /// <summary>PowerShell's -EncodedCommand and its abbreviations (-e, -ec, -enc, …), with - or / as the prefix.</summary>
    internal static bool IsEncodedOption(string word)
    {
        if (word.Length < 2 || word[0] is not ('-' or '/' or '–' or '—' or '―')) return false;
        var name = word[1..].ToLowerInvariant();
        var colon = name.IndexOf(':');
        if (colon >= 0) name = name[..colon];
        return name is "e" or "ec"
            || (name.Length >= 2 && ("encodedcommand".StartsWith(name, StringComparison.Ordinal) || "encodedarguments".StartsWith(name, StringComparison.Ordinal)));
    }
}
