using System.Text;

// cmd.exe for the device protections: statements split on & && || | and newlines, "…" quoting and
// ^ escapes, %VAR% expansion (%USERPROFILE% is the device's home; %TEMP%, %TMP%, %APPDATA%, %LOCALAPPDATA%
// and %PROGRAMDATA% their folders; anything else is only known at run time), ( … ) blocks, if/else and
// for … do, and nesting through cmd /c and powershell -Command.
internal sealed partial class DeviceShellAnalysis
{
    private abstract class CmdNode;

    private sealed class CmdSimple(List<DeviceArg> words, List<DeviceArg> writes, string source) : CmdNode
    {
        internal List<DeviceArg> Words { get; } = words;
        internal List<DeviceArg> Writes { get; } = writes;
        internal string Source { get; } = source;
    }

    /// <summary>A block, or the bodies of if/else and for: commands that may run, in order.</summary>
    private sealed class CmdGroup(List<CmdNode> items) : CmdNode
    {
        internal List<CmdNode> Items { get; } = items;
    }

    /// <summary>The command of <c>for /f … in ('command')</c>, which runs in a child cmd.</summary>
    private sealed class CmdNestedCode(string code) : CmdNode
    {
        internal string Code { get; } = code;
    }

    private static readonly string[] CmdComparisons = ["equ", "neq", "lss", "leq", "gtr", "geq"];

    private sealed class CmdParser(string text, DevicePathContext paths)
    {
        private int _pos;

        /// <summary>True while the text is simple commands joined only by &amp;&amp;.</summary>
        internal bool Exact { get; private set; } = true;

        internal List<CmdNode> Parse() => List(inBlock: false);

        private char Peek(int offset) => _pos + offset < text.Length ? text[_pos + offset] : '\0';

        private void SkipBlanks(bool punctuation = false)
        {
            while (_pos < text.Length && (text[_pos] is ' ' or '\t' || punctuation && text[_pos] is ',' or ';' or '=')) _pos++;
        }

        private void SkipLine()
        {
            while (_pos < text.Length && text[_pos] is not ('\r' or '\n')) _pos++;
        }

        private List<CmdNode> List(bool inBlock)
        {
            var items = new List<CmdNode>();
            while (true)
            {
                SkipBlanks();
                if (_pos >= text.Length || inBlock && text[_pos] == ')') break;
                if (text[_pos] is '\r' or '\n')
                {
                    _pos++;
                    if (items.Count > 0) Exact = false;
                    continue;
                }
                var before = _pos;
                if (Command(inBlock) is { } node)
                {
                    if (node is not CmdSimple) Exact = false;
                    items.Add(node);
                }
                SkipBlanks();
                if (_pos >= text.Length) break;
                if (text[_pos] == '&' && Peek(1) == '&') _pos += 2;
                else if (text[_pos] is '&' or '|')
                {
                    Exact = false;
                    _pos += text[_pos] == Peek(1) ? 2 : 1;
                }
                else if (_pos == before) _pos++; // a character no command can start with
            }
            return items;
        }

        private CmdNode? Command(bool inBlock)
        {
            SkipBlanks();
            while (_pos < text.Length && text[_pos] == '@') _pos++;
            SkipBlanks();
            if (_pos >= text.Length) return null;
            if (text[_pos] == '(')
            {
                _pos++;
                var items = List(inBlock: true);
                if (_pos < text.Length && text[_pos] == ')') _pos++;
                return new CmdGroup(items);
            }
            if (text[_pos] == ':')
            {
                SkipLine(); // a label or a :: comment
                return null;
            }
            var start = _pos;
            var first = Word(punctuation: false, inBlock);
            switch (first?.Text?.ToLowerInvariant())
            {
                case "rem":
                    SkipLine();
                    return null;
                case "if":
                    {
                        Condition(inBlock);
                        var bodies = new List<CmdNode>();
                        if (Command(inBlock) is { } then) bodies.Add(then);
                        SkipBlanks();
                        var save = _pos;
                        if (Word(punctuation: false, inBlock)?.Text?.Equals("else", StringComparison.OrdinalIgnoreCase) == true)
                        {
                            if (Command(inBlock) is { } otherwise) bodies.Add(otherwise);
                        }
                        else _pos = save;
                        return new CmdGroup(bodies);
                    }
                case "for":
                    {
                        var bodies = ForHead(inBlock);
                        if (Command(inBlock) is { } body) bodies.Add(body);
                        return new CmdGroup(bodies);
                    }
            }
            return Simple(first, start, inBlock);
        }

        // if [/i] [not] exist X | defined X | errorlevel N | cmdextversion N | a==b | a OP b
        private void Condition(bool inBlock)
        {
            var word = Word(false, inBlock);
            if (word?.Text?.Equals("/i", StringComparison.OrdinalIgnoreCase) == true) word = Word(false, inBlock);
            if (word?.Text?.Equals("not", StringComparison.OrdinalIgnoreCase) == true) word = Word(false, inBlock);
            if (word is null) return;
            if (word.Value.Text?.ToLowerInvariant() is "exist" or "defined" or "errorlevel" or "cmdextversion")
            {
                Word(false, inBlock);
                return;
            }
            if (word.Value.Source.Contains("==", StringComparison.Ordinal))
            {
                if (word.Value.Source.EndsWith("==", StringComparison.Ordinal)) Word(false, inBlock);
                return;
            }
            var save = _pos;
            var operation = Word(false, inBlock);
            if (operation is { Source: var source } && (source.StartsWith("==", StringComparison.Ordinal)
                || CmdComparisons.Contains(source.ToLowerInvariant())))
            {
                if (source is "==" || CmdComparisons.Contains(source.ToLowerInvariant())) Word(false, inBlock);
                return;
            }
            _pos = save;
        }

        // for [options] %%x in (set) do: the set of for /f may be a command in single quotes (or backquotes).
        private List<CmdNode> ForHead(bool inBlock)
        {
            var nested = new List<CmdNode>();
            while (true)
            {
                SkipBlanks();
                if (_pos >= text.Length || text[_pos] is '\r' or '\n') return nested;
                if (text[_pos] == '(')
                {
                    var close = _pos + 1;
                    var quoted = false;
                    while (close < text.Length && (quoted || text[close] != ')'))
                    {
                        if (text[close] == '"') quoted = !quoted;
                        close++;
                    }
                    var set = text[(_pos + 1)..Math.Min(close, text.Length)].Trim();
                    if (set.Length >= 2 && set[0] is '\'' or '`' && set[^1] == set[0]) nested.Add(new CmdNestedCode(set[1..^1]));
                    _pos = Math.Min(close + 1, text.Length);
                    continue;
                }
                var word = Word(false, inBlock);
                if (word is null || word.Value.Text?.Equals("do", StringComparison.OrdinalIgnoreCase) == true) return nested;
            }
        }

        private CmdSimple Simple(DeviceArg? first, int start, bool inBlock)
        {
            var words = new List<DeviceArg>();
            var writes = new List<DeviceArg>();
            if (first is { } name) words.Add(name);
            // del, erase, rd and rmdir also separate their arguments with , ; and =.
            var punctuation = first?.Text is { } command && NativeName(command, windows: true) is "del" or "erase" or "rd" or "rmdir";
            while (true)
            {
                SkipBlanks(punctuation);
                if (_pos >= text.Length) break;
                var character = text[_pos];
                if (character is '\r' or '\n' or '&' or '|' || inBlock && character == ')') break;
                if (character is '>' or '<' || char.IsAsciiDigit(character) && Peek(1) == '>')
                {
                    Redirect(writes, inBlock);
                    continue;
                }
                if (Word(punctuation, inBlock) is { } word) words.Add(word);
                else _pos++;
            }
            return new(words, writes, text[start.._pos].Trim());
        }

        private void Redirect(List<DeviceArg> writes, bool inBlock)
        {
            if (char.IsAsciiDigit(text[_pos])) _pos++;
            var output = text[_pos] == '>';
            _pos++;
            if (output && Peek(0) == '>') _pos++;
            if (Peek(0) == '&' && char.IsAsciiDigit(Peek(1)))
            {
                _pos += 2; // 2>&1 duplicates a handle
                return;
            }
            SkipBlanks();
            if (Word(false, inBlock) is { } target && output) writes.Add(target with { Glob = -1 });
        }

        /// <summary>One word: quotes removed, ^ escapes applied, %VAR% expanded where known.</summary>
        private DeviceArg? Word(bool punctuation, bool inBlock)
        {
            SkipBlanks(punctuation);
            if (_pos >= text.Length) return null;
            var first = text[_pos];
            if (first is '\r' or '\n' or '&' or '|' or '<' or '>' || inBlock && first == ')' || char.IsAsciiDigit(first) && Peek(1) == '>')
                return null;
            var start = _pos;
            var value = new StringBuilder();
            var glob = -1;
            var dynamic = false;
            var quoted = false;
            while (_pos < text.Length)
            {
                var character = text[_pos];
                if (character is '\r' or '\n') break;
                if (!quoted)
                {
                    if (character is ' ' or '\t' or '&' or '|' or '<' or '>' || inBlock && character == ')'
                        || punctuation && character is ',' or ';' or '=') break;
                    if (character == '^')
                    {
                        if (Peek(1) is '\r' or '\n')
                        {
                            _pos += Peek(1) == '\r' && Peek(2) == '\n' ? 3 : 2; // line continuation
                            continue;
                        }
                        if (_pos + 1 < text.Length) value.Append(text[_pos + 1]);
                        _pos += 2;
                        continue;
                    }
                }
                if (character == '"')
                {
                    quoted = !quoted;
                    _pos++;
                    continue;
                }
                if (character == '%')
                {
                    Percent(value, ref dynamic);
                    continue;
                }
                if (character == '!' && text.IndexOf('!', _pos + 1) is var bang and > 0
                    && text[(_pos + 1)..bang].All(name => char.IsLetterOrDigit(name) || name is '_' or ':' or '~' or '='))
                {
                    // Delayed expansion (cmd /v:on) reads !NAME! when the command runs.
                    dynamic = true;
                    _pos = bang + 1;
                    continue;
                }
                if (glob < 0 && character is '*' or '?') glob = value.Length;
                value.Append(character);
                _pos++;
            }
            var source = text[start.._pos];
            return new DeviceArg(dynamic ? null : value.ToString(), dynamic ? -1 : glob, source);
        }

        private void Percent(StringBuilder value, ref bool dynamic)
        {
            var next = Peek(1);
            if (next == '%' || next == '~' || char.IsAsciiDigit(next) || next == '*')
            {
                // %%x and %x (for variables), %~dp0, %1 and %*: values only known at run time.
                _pos += next == '%' ? 3 : 2;
                if (next == '~')
                    while (_pos < text.Length && (char.IsLetterOrDigit(text[_pos]) || text[_pos] is '$' or ':')) _pos++;
                dynamic = true;
                return;
            }
            var close = text.IndexOf('%', _pos + 1);
            if (close < 0 || text[(_pos + 1)..close].Any(character => character is ' ' or '\t' or '"' or '\r' or '\n') || close == _pos + 1)
            {
                if (char.IsAsciiLetter(next))
                {
                    // %f: a for variable on the command line.
                    _pos += 2;
                    dynamic = true;
                    return;
                }
                value.Append('%');
                _pos++;
                return;
            }
            var name = text[(_pos + 1)..close];
            _pos = close + 1;
            if (name.Equals("USERPROFILE", StringComparison.OrdinalIgnoreCase) && paths.Model.IsWindows && paths.Home is { } home)
                value.Append(home);
            else if (paths.WindowsFolder(name) is { } folder) value.Append(folder);
            else dynamic = true;
        }
    }

    private void AnalyzeCmd(string code, IReadOnlyList<string>? start, int depth)
    {
        var parser = new CmdParser(code, paths);
        var items = parser.Parse();
        var cwd = new DeviceCwd(start, parser.Exact);
        CmdItems(items, cwd, depth, nested: false);
    }

    private void CmdItems(List<CmdNode> items, DeviceCwd cwd, int depth, bool nested)
    {
        foreach (var item in items)
            switch (item)
            {
                case CmdGroup group:
                    CmdItems(group.Items, cwd, depth, nested: true);
                    break;
                case CmdNestedCode child:
                    Nested(DeviceShellFamily.Cmd, "cmd", child.Code, cwd.Current, depth, child.Code);
                    break;
                case CmdSimple simple:
                    if (nested) cwd.Widen(); // a directory change in a block or branch may or may not run
                    foreach (var write in simple.Writes) Write(Target(write, cwd.Everything));
                    CmdCommand(simple.Words, simple.Source, cwd, depth);
                    break;
            }
    }

    private void CmdCommand(IReadOnlyList<DeviceArg> words, string display, DeviceCwd cwd, int depth)
    {
        if (words.Count == 0) return;
        if (words[0].Text is not { } written)
        {
            Catastrophe($"Runs a command whose name is only known when it runs ({words[0].Source}), so it can't be checked before it runs.", display);
            return;
        }
        AliasUse([(written, words[0].Source), .. words.Skip(1).Select(word => (word.Text, word.Source))], cwd.Current, depth, display);
        if (written.Length == 2 && char.IsAsciiLetter(written[0]) && written[1] == ':')
        {
            cwd.Lose(); // D: switches to that drive's own current directory
            return;
        }
        var arguments = words.Skip(1).ToArray();
        // cmd reads an internal command's name up to a delimiter: del/q x, rd/s/q x, cd.. and cd\ are valid.
        if (InternalCommandPrefix().Match(written) is { Success: true } prefix && words[0].Source.StartsWith(prefix.Value, StringComparison.OrdinalIgnoreCase))
        {
            arguments = [.. SplitSwitches(written[prefix.Length..]), .. arguments];
            written = prefix.Value;
        }
        var name = NativeName(written, windows: true);
        switch (name)
        {
            case "del" or "erase" or "rd" or "rmdir":
                foreach (var argument in arguments)
                    if (argument.Text?.StartsWith('/') != true && argument.Text?.Length != 0)
                        Delete(Target(argument, cwd.Current), folderItself: name is "rd" or "rmdir");
                return;
            case "cd" or "chdir" or "pushd":
                CmdChangeDirectory(arguments, name == "pushd", cwd);
                return;
            case "copy" or "move":
                CmdCopy(name, arguments, cwd);
                return;
            case "popd":
                cwd.Widen();
                return;
            case "call":
                if (arguments.Length > 0 && arguments[0].Text?.StartsWith(':') != true) CmdCommand(arguments, display, cwd, depth);
                return;
            case "start":
                {
                    // start ["title"] [/d path] [/b /wait /min …] command [arguments]
                    var index = 0;
                    if (index < arguments.Length && arguments[index].Source.StartsWith('"')) index++;
                    var directory = cwd;
                    for (; index < arguments.Length && arguments[index].Text is { Length: > 1 } option && option[0] == '/'; index++)
                        if (option.StartsWith("/d", StringComparison.OrdinalIgnoreCase))
                        {
                            DeviceArg? folder = option.Length > 2 ? DeviceArg.Literal(option[2..]) : ++index < arguments.Length ? arguments[index] : null;
                            directory = StartedIn(folder is { } start ? Target(start with { Glob = -1 }, cwd.Current) : null);
                        }
                        else if (option.ToLowerInvariant() is "/node" or "/affinity") index++;
                    CmdCommand(arguments.Skip(index).ToArray(), display, directory, depth);
                    return;
                }
        }
        Native(DeviceShellFamily.Cmd, name, arguments, display, display, cwd, depth, null);
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"^(?:del|erase|rd|rmdir|cd|chdir|pushd|copy|move)(?=[/\\.,;=+])",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant)]
    private static partial System.Text.RegularExpressions.Regex InternalCommandPrefix();

    // "/s/q" is two switches; "..\x" or "\" is a path.
    private static IEnumerable<DeviceArg> SplitSwitches(string rest)
    {
        if (!rest.StartsWith('/')) return [DeviceArg.Literal(rest)];
        return rest.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(part => DeviceArg.Literal("/" + part));
    }

    /// <summary>
    /// copy SOURCE[+SOURCE…] [DESTINATION] and move SOURCE DESTINATION write the destination (copy: the working directory when
    /// it is left out) and, in a folder, each source's name in it; copy a+b with no destination appends b to a.
    /// </summary>
    private void CmdCopy(string name, IReadOnlyList<DeviceArg> arguments, DeviceCwd cwd)
    {
        var words = arguments.Where(argument => argument.Text?.StartsWith('/') != true).ToArray();
        if (words.Length == 0) return;
        var directories = cwd.Everything;
        bool Joins(DeviceArg word) => word.Text?.Contains('+') == true;
        // A destination is a last word that is not joined to the one before it by +.
        if (words.Length >= 2 && !Joins(words[^1]) && words[^2].Text?.EndsWith('+') != true)
            CopyWrites(Target(words[^1] with { Glob = -1 }, directories), words[^1], [.. words[..^1].Where(word => !Joins(word))], directories);
        else if (words.Any(Joins))
        {
            if (words[0].Text?.Split('+')[0] is { Length: > 0 } first) Write(Target(DeviceArg.Literal(first), directories));
        }
        else if (name == "copy") CopyWrites(null, null, words, directories);
    }

    private void CmdChangeDirectory(IReadOnlyList<DeviceArg> arguments, bool pushd, DeviceCwd cwd)
    {
        var changeDrive = pushd || arguments.Any(argument => argument.Text?.Equals("/d", StringComparison.OrdinalIgnoreCase) == true);
        var operands = arguments.Where(argument => argument.Text?.Equals("/d", StringComparison.OrdinalIgnoreCase) != true).ToArray();
        if (operands.Length == 0) return; // prints the directory
        if (operands.Any(argument => argument.Text is null))
        {
            cwd.Lose();
            return;
        }
        var path = string.Join(' ', operands.Select(argument => argument.Text)).Trim();
        if (path.Length == 2 && path[1] == ':') return; // cd D: prints D's directory
        cwd.Change(directory =>
        {
            if (Model.Resolve(path, directory) is not { } next) return null;
            // Without /d, cd to another drive sets that drive's directory and leaves this one.
            return !changeDrive && directory is not null && !Model.Root(next).Equals(Model.Root(directory), StringComparison.OrdinalIgnoreCase)
                ? directory : next;
        });
    }

    /// <summary>cmd /c and /k run the rest of the line as a cmd command (/s strips one pair of outer quotes).</summary>
    /// <param name="fromCmd">
    /// The line comes from cmd itself, which passes its words on as written (quotes kept, ^ escapes applied); PowerShell, Bash
    /// and Start-Process quote an argument that contains a space, so "C:\my dir" stays one path.
    /// </param>
    private void CmdCommandLine(IReadOnlyList<DeviceArg> arguments, string display, DeviceCwd cwd, int depth, bool fromCmd)
    {
        for (var index = 0; index < arguments.Count; index++)
        {
            if (arguments[index].Text is not { } option)
            {
                Catastrophe("Runs cmd with an argument that can't be known before it runs.", display);
                return;
            }
            var lower = option.ToLowerInvariant().Replace("//", "/", StringComparison.Ordinal);
            if (!lower.StartsWith("/c", StringComparison.Ordinal) && !lower.StartsWith("/k", StringComparison.Ordinal))
            {
                if (!lower.StartsWith('/')) return;
                continue;
            }
            var rest = arguments.Skip(index + 1).ToList();
            if (lower.Length > 2) rest.Insert(0, DeviceArg.Literal(option[(option.IndexOf(lower[1..2], StringComparison.OrdinalIgnoreCase) + 1)..]));
            if (rest.Count == 0) return;
            // From cmd, a %VAR% the outer line left unknown stays one for the inner one.
            if (!fromCmd && rest.Any(argument => argument.Text is null))
            {
                Catastrophe("Runs cmd /c with a command that can't be known before it runs.", display);
                return;
            }
            var code = string.Join(' ', rest.Select(argument => fromCmd ? CmdPassedText(argument.Source)
                : argument.Text!.AsSpan().IndexOfAny(" \t") >= 0 && !argument.Text!.Contains('"') ? "\"" + argument.Text + "\"" : argument.Text!)).Trim();
            if (code.Length >= 2 && code[0] == '"' && code[^1] == '"') code = code[1..^1];
            Nested(DeviceShellFamily.Cmd, "cmd", code, cwd.Current, depth, display);
            return;
        }
    }

    /// <summary>A cmd word as cmd passes it to a program: quotes kept, ^ escapes outside quotes applied.</summary>
    private static string CmdPassedText(string source)
    {
        var text = new StringBuilder(source.Length);
        var quoted = false;
        for (var index = 0; index < source.Length; index++)
        {
            var character = source[index];
            if (character == '"') quoted = !quoted;
            else if (character == '^' && !quoted && index + 1 < source.Length) character = source[++index];
            text.Append(character);
        }
        return text.ToString();
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"@(?:path|relpath|file|fname|ext|isdir|fsize|fdate|ftime)\b",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant)]
    private static partial System.Text.RegularExpressions.Regex ForFilesVariable();

    [System.Text.RegularExpressions.GeneratedRegex(@"0x([0-9A-Fa-f]{2})", System.Text.RegularExpressions.RegexOptions.CultureInvariant)]
    private static partial System.Text.RegularExpressions.Regex ForFilesHex();

    /// <summary>
    /// forfiles runs its /c command (default cmd /c echo @file) for each file under /p (default the current folder), in that
    /// file's folder: its @ variables name files under /p, so cmd /c del @path deletes there.
    /// </summary>
    private void ForFiles(IReadOnlyList<DeviceArg> arguments, string display, DeviceCwd cwd, int depth)
    {
        DeviceArg? folder = null;
        DeviceArg? command = null;
        for (var index = 0; index + 1 < arguments.Count; index++)
        {
            var option = arguments[index].Text?.ToLowerInvariant();
            if (option is "/p" or "-p") folder = arguments[++index];
            else if (option is "/c" or "-c") command = arguments[++index];
        }
        if (command is null) return;
        if (command.Value.Text is not { } code)
        {
            Catastrophe("Runs forfiles with a command that can't be known before it runs.", display);
            return;
        }
        var start = folder is { } written ? Target(written, cwd.Current) : new DeviceTarget(".", cwd.Current ?? [], false);
        var known = start is { Glob: false, Paths: [var path] } ? path : null;
        code = ForFilesHex().Replace(code, match => ((char)Convert.ToInt32(match.Groups[1].Value, 16)).ToString());
        code = ForFilesVariable().Replace(code, match => known is null ? "%FORFILES_FILE%"
            : match.Value.ToLowerInvariant() is "@path" or "@relpath" ? "\"" + Model.Combine(known, "*") + "\"" : "*");
        Nested(DeviceShellFamily.Cmd, "cmd", code, known is null ? null : [known], depth, display);
    }
}
