using System.Text;
using System.Text.RegularExpressions;

/// <summary>Where a use of an alias is expanded.</summary>
internal enum DeviceAliasUse
{
    /// <summary>A command's first word: Bash and zsh aliases, PowerShell aliases and doskey macros.</summary>
    Command,
    /// <summary>Any word of a command: a zsh global alias (<c>alias -g</c>).</summary>
    AnyWord,
    /// <summary>A command word ending in <c>.NAME</c>, which the alias's text runs: a zsh suffix alias (<c>alias -s</c>).</summary>
    Suffix,
}

/// <summary>
/// An alias defined earlier in a command or in an earlier line of a terminal: its name, the shell that reads its text, and
/// that text (Bash or zsh code, a PowerShell command name, a doskey macro), or null when it is only known at run time.
/// </summary>
internal sealed record DeviceAlias(string Name, DeviceShellFamily Family, string? Text, DeviceAliasUse Use = DeviceAliasUse.Command);

// Aliases (device-protections.md "Aliases"): a later use of an alias runs its text, so each use is read with the alias's text
// in its place, as well as it is written. Its text is also read where it is defined.
internal sealed partial class DeviceShellAnalysis
{
    /// <summary>Aliases a command or terminal can define before a further one asks.</summary>
    internal const int MaxAliases = 64;
    /// <summary>Alias text longer than this is not kept, so its uses ask.</summary>
    internal const int MaxAliasText = 4096;
    /// <summary>Uses kept for aliases defined later in the same command (PowerShell resolves a command when it runs).</summary>
    private const int MaxAliasUses = 512;

    // An argument that is only known when the command runs (xargs and find -exec pass their input there).
    private const string RuntimeInput = "\"$HARNESS_RUNTIME_INPUT\"";

    private readonly List<DeviceAlias> _aliases = [.. aliases ?? []];
    private readonly HashSet<string> _expanding = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<AliasUseSite> _uses = [];
    private int? _usesFullAt;

    /// <summary>The aliases defined so far: those given and those the analysed command defines.</summary>
    internal IReadOnlyList<DeviceAlias> Aliases => _aliases;

    /// <param name="Seen">How many aliases were defined when it was read: those it was already read with.</param>
    private sealed record AliasUseSite(IReadOnlyList<(string? Literal, string Source)> Words, IReadOnlyList<string>? Cwd, int Depth, string Display)
    {
        internal int Seen;
    }

    private void DefineAlias(string name, DeviceShellFamily family, string? text, string display, DeviceAliasUse use = DeviceAliasUse.Command)
    {
        if (name.Length == 0) return;
        var alias = new DeviceAlias(name, family, text is { Length: > MaxAliasText } ? null : text, use);
        if (_aliases.Contains(alias)) return;
        if (_aliases.Count >= MaxAliases)
        {
            Catastrophe($"Defines more than {MaxAliases} aliases, too many to follow to their later uses.", display);
            return;
        }
        _aliases.Add(alias);
    }

    /// <summary>
    /// A command's words, as <paramref name="Words"/> literal values (null when only known at run time) and as written: each alias
    /// it uses is read in its place, now and again at the end for aliases the rest of the command defines.
    /// </summary>
    private void AliasUse(IReadOnlyList<(string? Literal, string Source)> words, IReadOnlyList<string>? cwd, int depth, string display)
    {
        if (words.Count == 0) return;
        var site = new AliasUseSite(words, cwd, depth, display) { Seen = _aliases.Count };
        if (_uses.Count < MaxAliasUses) _uses.Add(site);
        else _usesFullAt ??= _aliases.Count;
        for (var index = 0; index < site.Seen; index++) ExpandAlias(_aliases[index], site);
    }

    /// <summary>Reads earlier uses with the aliases defined after them; called once the whole command was read.</summary>
    private void ExpandLaterAliases()
    {
        for (var pass = 0; pass <= MaxAliases; pass++)
        {
            var defined = _aliases.Count;
            for (var index = 0; index < _uses.Count; index++)
            {
                var site = _uses[index];
                while (site.Seen < _aliases.Count) ExpandAlias(_aliases[site.Seen++], site);
            }
            if (_aliases.Count == defined) break;
        }
        if (_usesFullAt is { } full && _aliases.Count > full)
            Catastrophe($"Defines an alias after more than {MaxAliasUses} commands, too many to check for uses of it.", "");
    }

    private void ExpandAlias(DeviceAlias alias, AliasUseSite site)
    {
        if (_expanding.Contains(alias.Name)) return; // an alias's own name in its text is not expanded again (alias ls='ls -F')
        var words = site.Words;
        bool Named(string? word) => string.Equals(word, alias.Name,
            alias.Family == DeviceShellFamily.Bash ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);
        var used = alias.Use switch
        {
            DeviceAliasUse.AnyWord => words.Any(word => Named(word.Literal)),
            DeviceAliasUse.Suffix => words[0].Literal is { } command && command.Length > alias.Name.Length + 1
                && command.EndsWith("." + alias.Name, StringComparison.Ordinal),
            _ => Named(words[0].Literal),
        };
        if (!used) return;
        if (alias.Text is not { } text)
        {
            Catastrophe($"Runs the alias {alias.Name}, whose text is only known when it runs, so it can't be checked before it runs.", site.Display);
            return;
        }
        var arguments = words.Skip(1).Select(word => word.Source).ToArray();
        var code = alias.Use switch
        {
            DeviceAliasUse.AnyWord => string.Join(' ', words.Select(word => Named(word.Literal) ? text : word.Source)),
            DeviceAliasUse.Suffix => text + " " + string.Join(' ', words.Select(word => word.Source)),
            _ => alias.Family switch
            {
                DeviceShellFamily.Cmd => DoskeyText(text, arguments),
                // A PowerShell alias names one command; the use's arguments follow it.
                DeviceShellFamily.PowerShell or DeviceShellFamily.WindowsPowerShell => "& '" + text.Replace("'", "''", StringComparison.Ordinal) + "' " + string.Join(' ', arguments),
                _ => text + " " + string.Join(' ', arguments),
            },
        };
        _expanding.Add(alias.Name);
        try
        {
            Nested(alias.Family, AliasShell(alias.Family), code, site.Cwd, site.Depth, site.Display);
        }
        finally
        {
            _expanding.Remove(alias.Name);
        }
    }

    private static string AliasShell(DeviceShellFamily family) => family switch
    {
        DeviceShellFamily.PowerShell => "pwsh",
        DeviceShellFamily.WindowsPowerShell => "powershell",
        DeviceShellFamily.Cmd => "cmd",
        _ => "bash",
    };

    /// <summary>
    /// A doskey macro's text for one use: <c>$1</c>…<c>$9</c> and <c>$*</c> are the use's arguments, <c>$T</c> separates commands,
    /// <c>$G</c>, <c>$L</c> and <c>$B</c> are <c>&gt;</c>, <c>&lt;</c> and <c>|</c>, <c>$$</c> is <c>$</c>. A macro that names no
    /// argument is read with them after it as well, which only reads more.
    /// </summary>
    private static string DoskeyText(string macro, IReadOnlyList<string> arguments)
    {
        var text = new StringBuilder();
        var named = false;
        for (var index = 0; index < macro.Length; index++)
        {
            if (macro[index] != '$' || index + 1 >= macro.Length)
            {
                text.Append(macro[index]);
                continue;
            }
            var next = char.ToUpperInvariant(macro[++index]);
            switch (next)
            {
                case '*':
                    named = true;
                    text.Append(string.Join(' ', arguments));
                    break;
                case >= '1' and <= '9':
                    named = true;
                    if (next - '1' < arguments.Count) text.Append(arguments[next - '1']);
                    break;
                case 'T':
                    text.Append(" & ");
                    break;
                case 'G':
                    text.Append('>');
                    break;
                case 'L':
                    text.Append('<');
                    break;
                case 'B':
                    text.Append('|');
                    break;
                case '$':
                    text.Append('$');
                    break;
                default:
                    text.Append('$').Append(macro[index]);
                    break;
            }
        }
        if (!named && arguments.Count > 0) text.Append(' ').Append(string.Join(' ', arguments));
        return text.ToString();
    }

    // ---- Definitions ----

    // A Bash or zsh alias name as written in a definition whose text is only known at run time: plain characters only.
    [GeneratedRegex(@"^[^\s'""\\$`=/;&|<>(){}]+$", RegexOptions.CultureInvariant)]
    private static partial Regex PlainAliasName();

    /// <summary>
    /// <c>alias [-g|-s] NAME=TEXT…</c> in Bash and zsh: the text is read as code where it is defined, and asks when it mentions a
    /// recognised command, which a later use's words could complete (<c>alias x=rm</c>); each use is read with it in its place.
    /// </summary>
    private void BashAliasDefinition(IReadOnlyList<DeviceArg> arguments, string display, DeviceCwd cwd, int depth)
    {
        var use = DeviceAliasUse.Command;
        foreach (var argument in arguments)
        {
            var definition = argument.Text ?? argument.Source;
            if (definition.Length > 1 && definition[0] is '-' or '+')
            {
                // zsh: -g defines global aliases (any word), -s suffix aliases.
                if (definition[0] == '-' && definition.Contains('g')) use = DeviceAliasUse.AnyWord;
                else if (definition[0] == '-' && definition.Contains('s')) use = DeviceAliasUse.Suffix;
                continue;
            }
            if (definition.IndexOf('=') is not (> 0 and var equals)) continue;
            var (name, text) = (definition[..equals], definition[(equals + 1)..]);
            if (argument.Text is not null) Nested(DeviceShellFamily.Bash, "bash", text, cwd.Current, depth, display);
            Mention(text, "bash alias");
            if (argument.Text is null && !PlainAliasName().IsMatch(name))
                Catastrophe($"Defines an alias whose name is only known when it runs ({name}), so its later uses can't be checked before they run.", display);
            else DefineAlias(name, DeviceShellFamily.Bash, argument.Text is null ? null : text, display, use);
        }
    }

    // BASH_ALIASES as a word that is not a plain read ($BASH_ALIASES, ${BASH_ALIASES[x]}, ${!BASH_ALIASES[@]}, ${#BASH_ALIASES[@]}).
    [GeneratedRegex(@"(?<![\w$!#{])BASH_ALIASES(?!\w)", RegexOptions.CultureInvariant)]
    private static partial Regex BashAliasesChange();

    /// <summary>
    /// Assignments to <c>BASH_ALIASES</c> define aliases: <c>BASH_ALIASES[x]=rm</c> is <c>alias x=rm</c>. Any other change of it
    /// (a whole-array assignment, <c>declare</c>, <c>read</c>, <c>printf -v</c>, a computed key) can't be followed, so it asks.
    /// </summary>
    private void BashAliasAssignments(string code, BashAnalysis analysis, DeviceCwd cwd, int depth)
    {
        const string unreadable = "Changes the shell's aliases through BASH_ALIASES in a way that can't be read, so their later uses can't be checked before they run.";
        foreach (var assignment in analysis.AliasAssignments)
        {
            if (assignment is not { Name.Literal: { } name, Value: { } value } || !PlainAliasName().IsMatch(name))
            {
                Catastrophe(unreadable, assignment.Source);
                continue;
            }
            if (value.Literal is { } text) Nested(DeviceShellFamily.Bash, "bash", text, cwd.Current, depth, assignment.Source);
            Mention(value.Literal ?? value.Source, "bash alias");
            // += adds to the alias's earlier text, which may be anything.
            DefineAlias(name, DeviceShellFamily.Bash, assignment.Append ? null : value.Literal, assignment.Source);
        }
        if (BashAliasesChange().Count(code) > analysis.AliasAssignments.Count) Catastrophe(unreadable, code);
    }

    private static readonly Dictionary<string, PsParameter> AliasParameters = new(StringComparer.Ordinal)
    {
        ["name"] = PsParameter.Name,
        ["value"] = PsParameter.Definition,
        // New-Item and Set-Item of an Alias: item.
        ["path"] = PsParameter.Path,
        ["literalpath"] = PsParameter.LiteralPath,
        ["pspath"] = PsParameter.LiteralPath,
        ["lp"] = PsParameter.LiteralPath,
        ["description"] = PsParameter.Value,
        ["option"] = PsParameter.Value,
        ["scope"] = PsParameter.Value,
        ["itemtype"] = PsParameter.Value,
        ["type"] = PsParameter.Value,
        ["credential"] = PsParameter.Value,
        ["filter"] = PsParameter.Value,
        ["include"] = PsParameter.Value,
        ["exclude"] = PsParameter.Value,
        ["passthru"] = PsParameter.Switch,
        ["force"] = PsParameter.Switch,
        ["whatif"] = PsParameter.Switch,
        ["confirm"] = PsParameter.Switch,
        ["verbose"] = PsParameter.Switch,
        ["debug"] = PsParameter.Switch,
    };

    /// <summary>
    /// <c>Set-Alias</c>/<c>New-Alias [-Name] NAME [-Value] COMMAND</c>, and <c>New-Item</c>/<c>Set-Item</c> of an <c>Alias:</c>
    /// item: later uses of the name run that command. A parameter this does not know asks, since the name and command can't be
    /// told apart then; a computed name or command already asks.
    /// </summary>
    private void PowerShellAliasDefinition(DeviceShellFamily family, IReadOnlyList<DeviceArg> arguments, string display)
    {
        string? name = null;
        string? value = null;
        var (nameSet, valueSet) = (false, false);
        for (var index = 0; index < arguments.Count; index++)
        {
            var argument = arguments[index];
            var word = argument.Text ?? argument.Source;
            // A positional argument (role null) is the alias's path or name, then its command.
            PsParameter? role = null;
            string? text;
            if (word.Length > 1 && IsDash(word[0]) && char.IsLetter(word[1]))
            {
                var colon = word.IndexOf(':');
                role = BindParameter(colon > 0 ? word[1..colon] : word[1..], AliasParameters);
                if (role == PsParameter.Switch) continue;
                if (role == PsParameter.Unknown)
                {
                    Catastrophe($"Defines an alias with a parameter this check can't read ({word}), so its later uses can't be checked before they run.", display);
                    return;
                }
                if (colon > 0) text = argument.Text?[(colon + 1)..];
                else if (index + 1 < arguments.Count) text = arguments[++index].Text;
                else continue;
            }
            else text = argument.Text;
            var item = text?.StartsWith("alias:", StringComparison.OrdinalIgnoreCase) == true ? text[6..].TrimStart('\\', '/') : null;
            if (role is PsParameter.Path or PsParameter.LiteralPath || role is null && item is not null)
            {
                if (item is { Length: > 0 }) (name, nameSet) = (item, true);
                continue;
            }
            if (role == PsParameter.Name || role is null && !nameSet) (name, nameSet) = (text, true);
            else if (role == PsParameter.Definition || role is null && !valueSet) (value, valueSet) = (text, true);
        }
        // Without a name or a command PowerShell asks for one (or fails); a computed one already asks.
        if (name is not null && valueSet) DefineAlias(name, family, value, display);
    }

    /// <summary>
    /// <c>doskey [/options] NAME=TEXT</c>: a console macro that runs its text wherever its name starts a later line.
    /// <c>/macrofile</c> loads macros from a file, which can't be read here, so it asks.
    /// </summary>
    private void DoskeyDefinition(IReadOnlyList<DeviceArg> arguments, string display)
    {
        var words = arguments.Select(argument => argument.Text ?? argument.Source).ToArray();
        var start = 0;
        for (; start < words.Length && words[start].StartsWith('/'); start++)
            if (words[start].StartsWith("/macrofile", StringComparison.OrdinalIgnoreCase))
                Catastrophe("Loads console macros from a file (doskey /macrofile), so their later uses can't be checked before they run.", display);
        var macro = string.Join(' ', words[start..]);
        if (macro.IndexOf('=') is not (> 0 and var equals)) return;
        Mention(macro[(equals + 1)..], "doskey macro");
        DefineAlias(macro[..equals].Trim(), DeviceShellFamily.Cmd, macro[(equals + 1)..], display);
    }

    // Words that define an alias or abbreviation (fish's abbr), or an Alias: item.
    [GeneratedRegex(@"(?<![\w.-])(?:alias|set-alias|sal|new-alias|nal|doskey|abbr)(?![\w.-])|BASH_ALIASES", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex AliasDefinitionWord();

    /// <summary>
    /// Text whose commands cannot be read: it asks when it mentions a recognised command (<see cref="Mention"/>), and when it
    /// may define an alias, whose later uses could then not be read with its text.
    /// </summary>
    private void Unreadable(string code, string shell)
    {
        Mention(code, shell);
        if (AliasDefinitionWord().Match(code) is { Success: true } definition)
            Catastrophe($"May define an alias ({definition.Value}) in text that can't be read before it runs, so its later uses can't be checked.", code);
    }

    /// <summary>In text read only for command names: each word that names an alias mentions its text too.</summary>
    private void MentionAliases(IReadOnlyList<string> tokens, string display)
    {
        if (_aliases.Count == 0) return;
        foreach (var alias in _aliases.ToArray())
        {
            if (_expanding.Contains(alias.Name) || !tokens.Any(token => string.Equals(token, alias.Name,
                    alias.Family == DeviceShellFamily.Bash ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase)
                || alias.Use == DeviceAliasUse.Suffix && token.EndsWith("." + alias.Name, StringComparison.Ordinal)))
                continue;
            if (alias.Text is not { } text)
            {
                Catastrophe($"Runs the alias {alias.Name}, whose text is only known when it runs, so it can't be checked before it runs.", display);
                continue;
            }
            _expanding.Add(alias.Name);
            try
            {
                Mention(text, AliasShell(alias.Family));
            }
            finally
            {
                _expanding.Remove(alias.Name);
            }
        }
    }
}
