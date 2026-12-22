using System.Text;
using System.Text.RegularExpressions;

// PowerShell (pwsh and Windows PowerShell) for the device protections: a conservative lexer for
// statements (; && || | and newlines), quoting ('…', "…" with backtick escapes, here-strings),
// parameters, aliases (case-insensitive) and nesting (subexpressions, script blocks, iex,
// cmd /c, powershell -Command, Start-Process). Text it cannot lex is scanned for command names.
internal sealed partial class DeviceShellAnalysis
{
    /// <summary>Script blocks, parentheses and subexpressions nested deeper than this ask.</summary>
    private const int MaxBlockNesting = 32;

    private enum PsKind { Word, Comma, Call, Dot, Assign }

    private sealed class PsToken
    {
        internal PsKind Kind;
        internal string Source = "";
        /// <summary>The value after quote removal and expansion; null when only known at run time.</summary>
        internal string? Text;
        internal int Glob = -1;
        /// <summary>Starts with an unquoted character that can begin a command name or parameter.</summary>
        internal bool Bare;
        internal bool ScriptBlock;
        internal bool Splat;

        // -Name:value with a run-time value (-Confirm:$false) is a parameter too; its value is unknown.
        internal bool IsParameter => Kind == PsKind.Word && Bare && (Text is { Length: > 1 } text
            ? text[0] == '-' && (char.IsLetter(text[1]) || text[1] == '?')
            : AttachedParameter().IsMatch(Source));

        internal DeviceArg Argument => new(Text, Glob, Source);
    }

    private sealed class PsElement
    {
        internal readonly List<PsToken> Tokens = [];
        /// <summary>Code inside parentheses, subexpressions and script blocks, in text order.</summary>
        internal readonly List<string> Nested = [];
        /// <summary>Redirection targets that write files.</summary>
        internal readonly List<PsToken> Writes = [];
        internal bool IsEmpty => Tokens.Count == 0 && Nested.Count == 0 && Writes.Count == 0;
    }

    private sealed class PsStatement(string separator)
    {
        /// <summary>The operator before this statement: "", ";", "&amp;&amp;", "||", "&amp;" or a newline.</summary>
        internal string Separator { get; } = separator;
        internal readonly List<PsElement> Elements = [];
    }

    [GeneratedRegex(@"^[-\u2013\u2014\u2015][A-Za-z][A-Za-z0-9_]*:", RegexOptions.CultureInvariant)]
    private static partial Regex AttachedParameter();

    private static bool IsSingleQuote(char character) => character is '\'' or '\u2018' or '\u2019' or '\u201A' or '\u201B';
    private static bool IsDoubleQuote(char character) => character is '"' or '\u201C' or '\u201D' or '\u201E';
    private static bool IsDash(char character) => character is '-' or '\u2013' or '\u2014' or '\u2015';
    private static bool IsBlank(char character) => character is ' ' or '\t' or '\f' or '\v' or '\u00A0' or '\u0085' or '\uFEFF';

    /// <summary>Lexes PowerShell text into statements; null when it is not valid PowerShell to this lexer.</summary>
    private sealed class PsLexer(string text, DevicePathContext paths, bool windowsPowerShell)
    {
        private int _pos;

        internal List<PsStatement>? Lex()
        {
            var statements = new List<PsStatement>();
            var statement = new PsStatement("");
            var element = new PsElement();
            var afterPipe = false;
            void EndElement()
            {
                if (!element.IsEmpty) statement.Elements.Add(element);
                element = new();
            }
            void EndStatement(string separator)
            {
                EndElement();
                if (statement.Elements.Count > 0) statements.Add(statement);
                statement = new(statements.Count == 0 && statement.Elements.Count == 0 ? statement.Separator : separator);
            }
            while (true)
            {
                SkipBlanks();
                if (_pos >= text.Length) break;
                var character = text[_pos];
                if (character is '\r' or '\n')
                {
                    _pos++;
                    if (!afterPipe) EndStatement("\n");
                    continue;
                }
                afterPipe = false;
                if (character == '#')
                {
                    SkipLine();
                    continue;
                }
                if (character == '<' && Peek(1) == '#')
                {
                    var end = text.IndexOf("#>", _pos + 2, StringComparison.Ordinal);
                    if (end < 0) return null;
                    _pos = end + 2;
                    continue;
                }
                if (character == ';') { _pos++; EndStatement(";"); continue; }
                if (character == '&' && Peek(1) == '&') { _pos += 2; EndStatement("&&"); continue; }
                if (character == '|' && Peek(1) == '|') { _pos += 2; EndStatement("||"); continue; }
                if (character == '|')
                {
                    _pos++;
                    EndElement();
                    afterPipe = true;
                    continue;
                }
                if (character == '&')
                {
                    _pos++;
                    if (element.Tokens.Count == 0) element.Tokens.Add(new() { Kind = PsKind.Call, Source = "&" });
                    else EndStatement("&");
                    continue;
                }
                if (character == ',') { _pos++; element.Tokens.Add(new() { Kind = PsKind.Comma, Source = "," }); continue; }
                if (character is ')' or '}') return null; // unbalanced: PowerShell would not run any of it
                if (character == '<') return null; // reserved for future use: a parse error
                if (character == '>' || (character is '*' or >= '1' and <= '6' && Peek(1) == '>'))
                {
                    if (!Redirect(element)) return null;
                    continue;
                }
                if (character == '.' && element.Tokens.Count == 0 && (_pos + 1 >= text.Length || IsBlank(text[_pos + 1])))
                {
                    _pos++;
                    element.Tokens.Add(new() { Kind = PsKind.Dot, Source = "." });
                    continue;
                }
                if (AssignmentLength() is > 0 and var length)
                {
                    _pos += length;
                    element.Tokens.Add(new() { Kind = PsKind.Assign, Source = "=" });
                    continue;
                }
                var token = Word(element);
                if (token is null) return null;
                element.Tokens.Add(token);
                if (token is { Bare: true, Text: "--%" }) StopParsing(element);
            }
            EndStatement("");
            return statements;
        }

        private char Peek(int offset) => _pos + offset < text.Length ? text[_pos + offset] : '\0';

        private void SkipBlanks()
        {
            while (_pos < text.Length)
            {
                if (IsBlank(text[_pos])) _pos++;
                else if (text[_pos] == '`' && Peek(1) is '\r' or '\n')
                {
                    _pos += 2;
                    if (text[_pos - 1] == '\r' && Peek(0) == '\n') _pos++;
                }
                else break;
            }
        }

        private void SkipLine()
        {
            while (_pos < text.Length && text[_pos] is not ('\r' or '\n')) _pos++;
        }

        // =, and the compound assignments, at the start of a token.
        private int AssignmentLength()
        {
            var character = text[_pos];
            if (character == '=' && Peek(1) != '=') return 1;
            if (character is '+' or '-' or '*' or '/' or '%' && Peek(1) == '=' && Peek(2) != '=') return 2;
            if (character == '?' && Peek(1) == '?' && Peek(2) == '=') return 3;
            return 0;
        }

        // > >> 2> 2>> *> *>> and the stream merges 2>&1, *>&1 (which write no file).
        private bool Redirect(PsElement element)
        {
            if (text[_pos] != '>') _pos++;
            _pos++;
            if (Peek(0) == '>') _pos++;
            if (Peek(0) == '&' && char.IsAsciiDigit(Peek(1)))
            {
                _pos += 2;
                return true;
            }
            SkipBlanks();
            if (_pos >= text.Length || text[_pos] is '\r' or '\n' or ';' or '|' or '&') return false;
            var target = Word(element);
            if (target is null) return false;
            target.Glob = -1;
            element.Writes.Add(target);
            return true;
        }

        // --% passes the rest of the line to a native program as it is written (only %VAR% expands).
        private void StopParsing(PsElement element)
        {
            var start = _pos;
            SkipLine();
            foreach (var word in text[start.._pos].Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries))
                element.Tokens.Add(new()
                {
                    Kind = PsKind.Word,
                    Source = word,
                    Bare = true,
                    Text = word.Contains('%') ? null : word,
                    Glob = word.AsSpan().IndexOfAny("*?"),
                });
        }

        /// <summary>One argument-mode word: adjacent quoted and unquoted pieces form one word.</summary>
        internal PsToken? Word(PsElement element)
        {
            var start = _pos;
            var first = text[_pos];
            if (first == '{')
            {
                if (Capture('{', '}') is not { } block) return null;
                element.Nested.Add(block);
                return new() { Kind = PsKind.Word, Source = text[start.._pos], ScriptBlock = true };
            }
            if (first == '@' && Peek(1) is '{' or '(')
            {
                _pos++;
                var close = text[_pos] == '{' ? '}' : ')';
                if (Capture(text[_pos], close) is not { } inner) return null;
                element.Nested.Add(inner);
                return new() { Kind = PsKind.Word, Source = text[start.._pos] };
            }
            if (first == '@' && (char.IsLetterOrDigit(Peek(1)) || Peek(1) == '_'))
            {
                _pos++;
                while (_pos < text.Length && (char.IsLetterOrDigit(text[_pos]) || text[_pos] == '_')) _pos++;
                return new() { Kind = PsKind.Word, Source = text[start.._pos], Splat = true };
            }
            if (first == '@' && (IsSingleQuote(Peek(1)) || IsDoubleQuote(Peek(1)))) return HereString(start);
            var value = new StringBuilder();
            // Positions whose characters came from an expansion; they are never wildcards.
            var expanded = new List<bool>();
            var dynamic = false;
            var expression = first is '$' or '[' or '(';
            var bare = !(first is '$' or '(' or '@' or '[' || IsSingleQuote(first) || IsDoubleQuote(first));
            void Append(char character, bool fromExpansion)
            {
                value.Append(character);
                expanded.Add(fromExpansion);
            }
            void AppendText(string expansion)
            {
                foreach (var character in expansion) Append(character, true);
            }
            while (_pos < text.Length)
            {
                var character = text[_pos];
                if (IsBlank(character) || character is '\r' or '\n' or ';' or '|' or ',' or ')' or '}' or '&' or '>' or '<') break;
                if (expression && _pos > start && AssignmentLength() > 0) break;
                if (_pos == start && IsDash(character) && character != '-')
                {
                    Append('-', false);
                    _pos++;
                    continue;
                }
                if (character == '(')
                {
                    if (Capture('(', ')') is not { } inner) return null;
                    element.Nested.Add(inner);
                    dynamic = true;
                    continue;
                }
                if (character == '`')
                {
                    if (Peek(1) is '\r' or '\n' or '\0') break;
                    // An escaped * or ? still reaches a -Path parameter as a wildcard: only an expansion's text is never one.
                    Append(Escape(Peek(1)), false);
                    _pos += 2;
                    continue;
                }
                if (IsSingleQuote(character))
                {
                    if (!SingleQuoted(Append)) return null;
                    continue;
                }
                if (IsDoubleQuote(character))
                {
                    if (!DoubleQuoted(element, Append, AppendText, ref dynamic)) return null;
                    continue;
                }
                if (character == '$')
                {
                    Variable(element, AppendText, ref dynamic, quoted: false);
                    continue;
                }
                Append(character, false);
                _pos++;
            }
            var result = new PsToken { Kind = PsKind.Word, Source = text[start.._pos], Bare = bare };
            if (!dynamic)
            {
                result.Text = value.ToString();
                result.Glob = WildcardIndex(result.Text, expanded);
            }
            return result;
        }

        private static int WildcardIndex(string value, List<bool> expanded)
        {
            for (var index = 0; index < value.Length; index++)
            {
                if (expanded[index]) continue;
                if (value[index] is '*' or '?') return index;
                if (value[index] == '[' && value.IndexOf(']', index + 1) > index) return index;
            }
            return -1;
        }

        private static char Escape(char character) => character switch
        {
            '0' => '\0',
            'a' => '\a',
            'b' => '\b',
            'e' => '\u001b',
            'f' => '\f',
            'n' => '\n',
            'r' => '\r',
            't' => '\t',
            'v' => '\v',
            _ => character,
        };

        private bool SingleQuoted(Action<char, bool> append)
        {
            _pos++;
            while (_pos < text.Length)
            {
                var character = text[_pos];
                if (IsSingleQuote(character))
                {
                    if (IsSingleQuote(Peek(1)))
                    {
                        append(character, false);
                        _pos += 2;
                        continue;
                    }
                    _pos++;
                    return true;
                }
                append(character, false);
                _pos++;
            }
            return false;
        }

        private bool DoubleQuoted(PsElement element, Action<char, bool> append, Action<string> appendText, ref bool dynamic)
        {
            _pos++;
            while (_pos < text.Length)
            {
                var character = text[_pos];
                if (IsDoubleQuote(character))
                {
                    if (IsDoubleQuote(Peek(1)))
                    {
                        append('"', false);
                        _pos += 2;
                        continue;
                    }
                    _pos++;
                    return true;
                }
                if (character == '`' && _pos + 1 < text.Length)
                {
                    append(Escape(text[_pos + 1]), false);
                    _pos += 2;
                    continue;
                }
                if (character == '$')
                {
                    Variable(element, appendText, ref dynamic, quoted: true);
                    continue;
                }
                append(character, false);
                _pos++;
            }
            return false;
        }

        private PsToken? HereString(int start)
        {
            var expandable = IsDoubleQuote(text[_pos + 1]);
            var bodyStart = text.IndexOf('\n', _pos + 2);
            if (bodyStart < 0 || text[(_pos + 2)..bodyStart].Trim().Length > 0) return null;
            var close = expandable ? "\"@" : "'@";
            var end = bodyStart;
            while (true)
            {
                end = text.IndexOf(close, end, StringComparison.Ordinal);
                if (end < 0) return null;
                var lineStart = text.LastIndexOf('\n', end - 1);
                if (lineStart >= 0 && text[(lineStart + 1)..end].Trim().Length == 0) break;
                end += 2;
            }
            var body = text[(bodyStart + 1)..Math.Max(bodyStart + 1, text.LastIndexOf('\n', end - 1))].TrimEnd('\r');
            _pos = end + 2;
            return new()
            {
                Kind = PsKind.Word,
                Source = text[start.._pos],
                Text = expandable && body.Contains('$') ? null : body,
            };
        }

        /// <summary>
        /// $name, ${name}, $env:NAME, $scope:name and $( … ). The home variables expand to the device's
        /// home ($HOME; $env:USERPROFILE on Windows, $env:HOME elsewhere), $env:TEMP, $env:TMP, $env:APPDATA,
        /// $env:LOCALAPPDATA and $env:ProgramData on Windows to their folders (<see cref="DevicePathContext.WindowsFolder"/>)
        /// and $PROFILE to the profile path; any other value is only known at run time.
        /// </summary>
        private void Variable(PsElement element, Action<string> appendText, ref bool dynamic, bool quoted)
        {
            var next = Peek(1);
            if (next == '(')
            {
                _pos++;
                if (Capture('(', ')') is { } inner) element.Nested.Add(inner);
                else _pos = text.Length;
                dynamic = true;
                return;
            }
            string name;
            if (next == '{')
            {
                var close = text.IndexOf('}', _pos + 2);
                if (close < 0)
                {
                    _pos = text.Length;
                    dynamic = true;
                    return;
                }
                name = text[(_pos + 2)..close];
                _pos = close + 1;
            }
            else if (char.IsLetterOrDigit(next) || next is '_' or '?' or ':')
            {
                var end = _pos + 1;
                while (end < text.Length && (char.IsLetterOrDigit(text[end]) || text[end] is '_' or '?' or ':')) end++;
                // A trailing colon belongs to the text after the variable ("$a:" is "$a" then ":").
                while (end > _pos + 1 && text[end - 1] == ':' && !text[(_pos + 1)..(end - 1)].Contains(':')) end--;
                name = text[(_pos + 1)..end];
                _pos = end;
            }
            else if (next is '$' or '^')
            {
                _pos += 2;
                dynamic = true;
                return;
            }
            else
            {
                appendText("$");
                _pos++;
                return;
            }
            var member = !quoted && _pos < text.Length && (text[_pos] == '[' || text[_pos] == '.' && char.IsLetter(Peek(1)));
            string? memberName = null;
            if (member)
            {
                var end = _pos + 1;
                while (end < text.Length && (char.IsLetterOrDigit(text[end]) || text[end] is '_' or '.' or '[' or ']')) end++;
                memberName = text[(_pos + 1)..end];
                _pos = end;
            }
            if (KnownValue(name, memberName) is { } value) appendText(value);
            else dynamic = true;
        }

        private string? KnownValue(string name, string? member)
        {
            if (member is null && name.StartsWith("env:", StringComparison.OrdinalIgnoreCase) && paths.WindowsFolder(name[4..]) is { } variableFolder)
                return variableFolder;
            if (paths.Home is not { } home) return null;
            var windows = paths.Model.IsWindows;
            var lower = name.ToLowerInvariant();
            if (lower == "profile")
            {
                // $PROFILE and its members name the profile files, which run at every PowerShell start.
                var folder = windows
                    ? paths.Model.Combine(home, "Documents", windowsPowerShell ? "WindowsPowerShell" : "PowerShell")
                    : paths.Model.Combine(home, ".config", "powershell");
                return paths.Model.Combine(folder, member is null || member.Equals("CurrentUserCurrentHost", StringComparison.OrdinalIgnoreCase)
                    ? "Microsoft.PowerShell_profile.ps1" : "profile.ps1");
            }
            if (member is not null) return null;
            return lower switch
            {
                "home" => home,
                "env:userprofile" when windows => home,
                "env:home" when !windows => home,
                _ => null,
            };
        }

        /// <summary>
        /// The text between a bracket at the current position and its match, skipping quoted text,
        /// comments and here-strings; null when unbalanced.
        /// </summary>
        internal string? Capture(char open, char close)
        {
            var start = _pos + 1;
            var depth = 0;
            while (_pos < text.Length)
            {
                var character = text[_pos];
                if (character == open) depth++;
                else if (character == close)
                {
                    depth--;
                    if (depth == 0)
                    {
                        _pos++;
                        return text[start..(_pos - 1)];
                    }
                }
                else if (character == '`') _pos++;
                else if (IsSingleQuote(character))
                {
                    if (!SingleQuoted((_, _) => { })) return null;
                    continue;
                }
                else if (IsDoubleQuote(character))
                {
                    if (!SkipDoubleQuoted()) return null;
                    continue;
                }
                else if (character == '#' && (_pos == 0 || IsBlank(text[_pos - 1]) || text[_pos - 1] is '\n' or '\r' or ';' or '{' or '('))
                {
                    SkipLine();
                    continue;
                }
                else if (character == '<' && Peek(1) == '#')
                {
                    var end = text.IndexOf("#>", _pos + 2, StringComparison.Ordinal);
                    if (end < 0) return null;
                    _pos = end + 2;
                    continue;
                }
                else if (character == '@' && (IsSingleQuote(Peek(1)) || IsDoubleQuote(Peek(1))) && HereString(_pos) is null) return null;
                _pos++;
            }
            return null;
        }

        private bool SkipDoubleQuoted()
        {
            _pos++;
            while (_pos < text.Length)
            {
                var character = text[_pos];
                if (character == '`') { _pos += 2; continue; }
                if (character == '$' && Peek(1) == '(')
                {
                    _pos++;
                    if (Capture('(', ')') is null) return false;
                    continue;
                }
                if (IsDoubleQuote(character))
                {
                    if (IsDoubleQuote(Peek(1))) { _pos += 2; continue; }
                    _pos++;
                    return true;
                }
                _pos++;
            }
            return false;
        }

        /// <summary>The text inside the parentheses that open at <paramref name="position"/>; null when they are unbalanced.</summary>
        internal string? CaptureAt(int position, out int end)
        {
            _pos = position;
            var inner = Capture('(', ')');
            end = _pos;
            return inner;
        }

        /// <summary>The argument of a .NET call such as <c>[IO.File]::Delete(…)</c> starting at <paramref name="position"/>.</summary>
        internal PsToken? ArgumentAt(int position, out int end)
        {
            _pos = position;
            SkipBlanks();
            end = _pos;
            if (_pos >= text.Length) return null;
            var token = Word(new PsElement());
            end = _pos;
            return token;
        }
    }

    private static readonly HashSet<string> PsKeywords = new(StringComparer.Ordinal)
    {
        "if", "elseif", "else", "switch", "while", "for", "foreach", "do", "until", "try", "catch", "finally", "trap", "function",
        "filter", "workflow", "param", "begin", "process", "end", "clean", "dynamicparam", "class", "enum", "using", "data",
        "break", "continue", "exit", "configuration", "parallel", "sequence", "inlinescript",
    };

    private void AnalyzePowerShell(string code, bool windowsPowerShell, IReadOnlyList<string>? start, int depth)
    {
        var shell = windowsPowerShell ? "powershell" : "pwsh";
        var statements = new PsLexer(code, paths, windowsPowerShell).Lex();
        if (statements is null)
        {
            Unreadable(code, shell);
            return;
        }
        // Exact working directories only for one chain of single commands joined by &&.
        var exact = statements.Skip(1).All(statement => statement.Separator == "&&") && statements.All(statement => statement.Elements.Count == 1);
        var cwd = new DeviceCwd(start, exact);
        PowerShellStatements(statements, windowsPowerShell, cwd, depth, 0);
        StaticDeletes(code, windowsPowerShell, cwd);
        InstanceDeletes(code, windowsPowerShell, cwd);
        ScriptBlockCreations(code, windowsPowerShell, cwd, depth);
    }

    private void PowerShellStatements(List<PsStatement> statements, bool windowsPowerShell, DeviceCwd cwd, int depth, int level)
    {
        foreach (var statement in statements)
            for (var index = 0; index < statement.Elements.Count; index++)
            {
                var element = statement.Elements[index];
                foreach (var nested in element.Nested)
                {
                    if (level + 1 > MaxBlockNesting)
                    {
                        Catastrophe($"Nests PowerShell blocks more than {MaxBlockNesting} levels deep, too deep to check before it runs.", nested);
                        continue;
                    }
                    if (new PsLexer(nested, paths, windowsPowerShell).Lex() is { } inner)
                    {
                        cwd.Widen(); // a directory change inside a block may or may not run
                        PowerShellStatements(inner, windowsPowerShell, cwd, depth, level + 1);
                    }
                    else Unreadable(nested, windowsPowerShell ? "powershell" : "pwsh");
                }
                foreach (var write in element.Writes) Write(Target(write.Argument, cwd.Everything));
                PowerShellElement(element.Tokens, piped: index > 0, windowsPowerShell, cwd, depth);
            }
    }

    private void PowerShellElement(List<PsToken> tokens, bool piped, bool windowsPowerShell, DeviceCwd cwd, int depth)
    {
        // $a = $b = command …: the value of an assignment is a pipeline.
        var offset = 0;
        while (tokens.Count - offset >= 2 && tokens[offset + 1].Kind == PsKind.Assign) offset += 2;
        if (offset >= tokens.Count) return;
        var display = string.Join(' ', tokens.Skip(offset).Select(token => token.Source));
        var first = tokens[offset];
        string name;
        int arguments;
        if (first.Kind is PsKind.Call or PsKind.Dot)
        {
            if (offset + 1 >= tokens.Count || tokens[offset + 1].ScriptBlock) return; // the block itself was analysed
            if (tokens[offset + 1].Text is not { } invoked)
            {
                Catastrophe($"Runs a command whose name is only known when it runs ({tokens[offset + 1].Source}), so it can't be checked before it runs.", display);
                return;
            }
            name = invoked;
            arguments = offset + 2;
        }
        else if (first is { Kind: PsKind.Word, Bare: true, ScriptBlock: false, Text: { Length: > 0 } word })
        {
            var keyword = word.ToLowerInvariant();
            if (keyword is "return" or "throw")
            {
                PowerShellElement(tokens.Skip(offset + 1).ToList(), piped, windowsPowerShell, cwd, depth);
                return;
            }
            if (PsKeywords.Contains(keyword)) return;
            name = word;
            arguments = offset + 1;
        }
        else return; // an expression; its parentheses and blocks were analysed
        PowerShellCommand(name, tokens.Skip(arguments).ToList(), piped, display, windowsPowerShell, cwd, depth);
    }

    private void PowerShellCommand(string written, List<PsToken> tokens, bool piped, string display, bool windowsPowerShell, DeviceCwd cwd, int depth)
    {
        var windows = Model.IsWindows;
        AliasUse([(written, written), .. tokens.Select(token => (token.Text, token.Source))], cwd.Current, depth, display);
        // Cmdlet and alias names are case-insensitive; a module-qualified name runs the cmdlet.
        var name = NativeName(written, windows: true);
        // An item of the Alias: drive is an alias: New-Item alias:x -Value Remove-Item is Set-Alias x Remove-Item, read as one.
        if (name is "new-item" or "ni" or "set-item" or "si"
            && tokens.Any(token => token.Text?.StartsWith("alias:", StringComparison.OrdinalIgnoreCase) == true))
            name = "set-alias";
        switch (name)
        {
            case "remove-item" or "ri" or "del" or "erase" or "rd":
            case "rm" or "rmdir" when windows: // on Linux and macOS these run the native programs
                RemoveItem(tokens, piped, display, cwd);
                return;
            case "set-location" or "cd" or "sl" or "chdir" or "push-location" or "pushd":
                SetLocation(tokens, cwd);
                return;
            case "pop-location" or "popd":
                cwd.Widen();
                return;
            case "set-content" or "add-content" or "out-file" or "tee-object":
            case "clear-content" or "clc": // empties its files: the write `$null > file` makes
            case "sc" when windowsPowerShell:
            case "ac" or "tee" when windows:
                ContentWrite(name is "out-file" or "tee-object" or "tee", tokens, cwd);
                return;
            case "copy-item" or "copy" or "cpi" or "move-item" or "move" or "mi":
            case "cp" or "mv" when windows: // on Linux and macOS these run the native programs
                CopyItem(tokens, cwd);
                return;
            case "new-item" or "ni":
                NewItem(tokens, cwd);
                return;
            case "invoke-command" or "icm":
                InvokeCommand(tokens, display);
                return;
            case "start-process" or "saps":
            case "start" when windows:
                StartProcess(tokens, display, cwd, depth);
                return;
            case "invoke-expression" or "iex":
                InvokeExpression(tokens, piped, display, windowsPowerShell, cwd, depth);
                return;
        }
        var arguments = tokens.Where(token => token.Kind != PsKind.Comma).Select(token => token.Argument).ToArray();
        Native(windowsPowerShell ? DeviceShellFamily.WindowsPowerShell : DeviceShellFamily.PowerShell, name, arguments, display, display, cwd, depth, null);
    }

    /// <param name="Definition">Set-Alias -Value: the command an alias runs.</param>
    private enum PsParameter { Unknown, Path, LiteralPath, Recurse, Value, Switch, Destination, Name, Definition }

    private static readonly string[] CommonValueParameters =
    [
        "erroraction", "warningaction", "informationaction", "progressaction", "errorvariable", "warningvariable",
        "informationvariable", "outvariable", "outbuffer", "pipelinevariable",
    ];

    private static readonly Dictionary<string, string> CommonAliases = new(StringComparer.Ordinal)
    {
        ["ea"] = "erroraction",
        ["wa"] = "warningaction",
        ["infa"] = "informationaction",
        ["proga"] = "progressaction",
        ["ev"] = "errorvariable",
        ["wv"] = "warningvariable",
        ["iv"] = "informationvariable",
        ["ov"] = "outvariable",
        ["ob"] = "outbuffer",
        ["pv"] = "pipelinevariable",
        ["vb"] = "verbose",
        ["db"] = "debug",
        ["wi"] = "whatif",
        ["cf"] = "confirm",
    };

    /// <summary>
    /// A parameter name as PowerShell binds it: an exact name or alias, or an unambiguous prefix. An
    /// ambiguous prefix that could be a path parameter is read as one (it only adds targets).
    /// </summary>
    private static PsParameter BindParameter(string written, IReadOnlyDictionary<string, PsParameter> parameters)
    {
        var name = written.ToLowerInvariant();
        if (CommonAliases.TryGetValue(name, out var common)) name = common;
        if (parameters.TryGetValue(name, out var exact)) return exact;
        var matches = parameters.Where(parameter => parameter.Key.StartsWith(name, StringComparison.Ordinal)).Select(parameter => parameter.Value)
            .Concat(CommonValueParameters.Where(parameter => parameter.StartsWith(name, StringComparison.Ordinal)).Select(_ => PsParameter.Value))
            .Distinct().ToArray();
        if (matches.Length == 0) return PsParameter.Unknown;
        if (matches.Contains(PsParameter.Path)) return PsParameter.Path;
        if (matches.Contains(PsParameter.LiteralPath)) return PsParameter.LiteralPath;
        return matches.Length == 1 ? matches[0] : matches.Contains(PsParameter.Value) ? PsParameter.Value : PsParameter.Switch;
    }

    /// <summary>The values a parameter binds: the attached -Name:value, or the next word and its comma-separated followers.</summary>
    private static List<PsToken> ParameterValues(List<PsToken> tokens, ref int index, string? attached, PsToken parameter)
    {
        if (attached is not null)
            return [new() { Kind = PsKind.Word, Source = parameter.Source, Text = parameter.Text is { } text ? text[(text.IndexOf(':') + 1)..] : null,
                Glob = parameter.Glob >= 0 ? parameter.Glob - (parameter.Text!.IndexOf(':') + 1) : -1 }];
        var values = new List<PsToken>();
        if (index + 1 >= tokens.Count) return values;
        values.Add(tokens[++index]);
        while (index + 2 < tokens.Count && tokens[index + 1].Kind == PsKind.Comma)
        {
            values.Add(tokens[index + 2]);
            index += 2;
        }
        return values;
    }

    /// <summary>
    /// Splits a parameter word into its name and whether a value is attached (-Path:C:\x).
    /// </summary>
    private static (string Name, string? Attached) ParameterName(PsToken token)
    {
        var text = token.Text ?? token.Source;
        var colon = text.IndexOf(':');
        return colon > 0 ? (text[1..colon], text[(colon + 1)..]) : (text[1..], null);
    }

    private static readonly Dictionary<string, PsParameter> RemoveItemParameters = new(StringComparer.Ordinal)
    {
        ["path"] = PsParameter.Path,
        ["literalpath"] = PsParameter.LiteralPath,
        ["pspath"] = PsParameter.LiteralPath,
        ["lp"] = PsParameter.LiteralPath,
        ["recurse"] = PsParameter.Recurse,
        ["filter"] = PsParameter.Value,
        ["include"] = PsParameter.Value,
        ["exclude"] = PsParameter.Value,
        ["credential"] = PsParameter.Value,
        ["stream"] = PsParameter.Value,
        ["force"] = PsParameter.Switch,
        ["whatif"] = PsParameter.Switch,
        ["confirm"] = PsParameter.Switch,
        ["verbose"] = PsParameter.Switch,
        ["debug"] = PsParameter.Switch,
        ["deletekey"] = PsParameter.Switch,
    };

    private void RemoveItem(List<PsToken> tokens, bool piped, string display, DeviceCwd cwd)
    {
        var (targets, recursive, bound) = ItemTargets(tokens);
        if (!bound && piped)
        {
            Delete(new("the items piped to Remove-Item", [], false), folderItself: false);
            return;
        }
        DeleteItems(targets, recursive, display, cwd);
    }

    /// <summary>The paths a Remove-Item or Get-Item names (-Path, -LiteralPath or positional), whether it recurses, and whether any is named.</summary>
    private static (List<(PsToken Token, bool Literal)> Targets, bool Recursive, bool Bound) ItemTargets(List<PsToken> tokens)
    {
        var targets = new List<(PsToken Token, bool Literal)>();
        var recursive = false;
        var bound = false;
        for (var index = 0; index < tokens.Count; index++)
        {
            var token = tokens[index];
            if (token.Kind == PsKind.Comma) continue;
            if (token.IsParameter)
            {
                var (written, attached) = ParameterName(token);
                var kind = BindParameter(written, RemoveItemParameters);
                switch (kind)
                {
                    case PsParameter.Path or PsParameter.LiteralPath:
                        bound = true;
                        foreach (var value in ParameterValues(tokens, ref index, attached, token))
                            targets.Add((value, kind == PsParameter.LiteralPath));
                        break;
                    case PsParameter.Recurse:
                        recursive = true;
                        break;
                    case PsParameter.Value:
                        if (attached is null) ParameterValues(tokens, ref index, null, token);
                        break;
                }
                continue;
            }
            bound = true;
            targets.Add((token, false));
        }
        return (targets, recursive, bound);
    }

    /// <summary>Deletes of PowerShell item paths: registry keys under HKLM or HKCR are catastrophic, other providers are not files.</summary>
    private void DeleteItems(List<(PsToken Token, bool Literal)> targets, bool recursive, string display, DeviceCwd cwd)
    {
        foreach (var (token, literal) in targets)
        {
            if (token.Splat)
            {
                Delete(new(token.Source, [], false), folderItself: false);
                continue;
            }
            var argument = literal ? token.Argument with { Glob = -1 } : token.Argument;
            if (argument.Text is { } text)
            {
                switch (PowerShellProvider(text, out var path))
                {
                    case PsProvider.Registry:
                        if (RegistryRoot(path) is not null)
                            Catastrophe($"Deletes the registry key {text}, which can stop Windows from working.", display);
                        continue;
                    case PsProvider.Other:
                        continue;
                    case PsProvider.Unknown:
                        argument = argument with { Text = null };
                        break;
                    default:
                        argument = argument with { Text = path, Glob = argument.Glob < 0 ? -1 : argument.Glob - (text.Length - path.Length) };
                        break;
                }
            }
            Delete(PowerShellPath(argument, cwd.Current), folderItself: recursive);
        }
    }

    private enum PsProvider { FileSystem, Registry, Other, Unknown }

    /// <summary>
    /// Which PowerShell provider a path names: a drive letter or plain path is the file system;
    /// HKLM:/HKCU:/Registry:: are the registry; Env:, Function:, Variable:, Alias:, Cert: and WSMan:
    /// are not files; any other drive is a PowerShell drive whose root is unknown here.
    /// </summary>
    private static PsProvider PowerShellProvider(string text, out string path)
    {
        path = text;
        var qualifier = text.IndexOf("::", StringComparison.Ordinal);
        if (qualifier > 0 && !text[..qualifier].Contains(':'))
        {
            var provider = text[..qualifier];
            provider = provider[(provider.LastIndexOf('\\') + 1)..].ToLowerInvariant();
            path = text[(qualifier + 2)..];
            return provider switch { "filesystem" => PsProvider.FileSystem, "registry" => PsProvider.Registry, _ => PsProvider.Other };
        }
        var colon = text.IndexOf(':');
        if (colon < 2 || text[..colon].Any(character => character is '\\' or '/' or ' ')) return PsProvider.FileSystem;
        return text[..colon].ToLowerInvariant() switch
        {
            "hklm" or "hkcu" or "hkcr" or "hku" or "hkcc" => PsProvider.Registry,
            "env" or "function" or "variable" or "alias" or "cert" or "wsman" => PsProvider.Other,
            _ => PsProvider.Unknown,
        };
    }

    /// <summary>HKLM or HKCR (the machine-wide keys the spec protects) for a registry path, else null.</summary>
    private static string? RegistryRoot(string path)
    {
        var root = path.TrimStart('\\').Split('\\', '/')[0].TrimEnd(':').ToUpperInvariant();
        return root switch
        {
            "HKLM" or "HKEY_LOCAL_MACHINE" => "HKLM",
            "HKCR" or "HKEY_CLASSES_ROOT" => "HKCR",
            _ => null,
        };
    }

    private static readonly Dictionary<string, PsParameter> SetLocationParameters = new(StringComparer.Ordinal)
    {
        ["path"] = PsParameter.Path,
        ["literalpath"] = PsParameter.LiteralPath,
        ["pspath"] = PsParameter.LiteralPath,
        ["lp"] = PsParameter.LiteralPath,
        ["passthru"] = PsParameter.Switch,
        ["stackname"] = PsParameter.Value,
    };

    private void SetLocation(List<PsToken> tokens, DeviceCwd cwd)
    {
        PsToken? target = null;
        for (var index = 0; index < tokens.Count && target is null; index++)
        {
            var token = tokens[index];
            if (token.Kind == PsKind.Comma) continue;
            if (!token.IsParameter)
            {
                target = token;
                break;
            }
            var (written, attached) = ParameterName(token);
            switch (BindParameter(written, SetLocationParameters))
            {
                case PsParameter.Path or PsParameter.LiteralPath:
                    target = ParameterValues(tokens, ref index, attached, token).FirstOrDefault();
                    break;
                case PsParameter.Value:
                    if (attached is null) ParameterValues(tokens, ref index, null, token);
                    break;
            }
        }
        if (target is null)
        {
            // pwsh's Set-Location with no path goes home; Windows PowerShell stays.
            cwd.Widen();
            if (paths.Home is { } home) cwd.Change(_ => home);
            else cwd.Lose();
            return;
        }
        if (target.Text is not { } text || PowerShellProvider(text, out _) != PsProvider.FileSystem) cwd.Lose();
        else if (text == "-" || text == "+") cwd.Widen();
        else
        {
            var path = ExpandPowerShellTilde(text);
            if (path is null) cwd.Lose();
            else cwd.Change(directory => Model.Resolve(path, directory));
        }
    }

    // PowerShell's file system provider resolves a leading ~ to the home folder, quoted or not.
    private string? ExpandPowerShellTilde(string text)
    {
        if (!text.StartsWith('~')) return text;
        if (text.Length > 1 && text[1] is not ('/' or '\\')) return text;
        return paths.Home is { } home ? home + text[1..] : null;
    }

    private DeviceTarget PowerShellPath(DeviceArg argument, IReadOnlyList<string>? directories)
    {
        if (argument.Text is { } text && ExpandPowerShellTilde(text) is var expanded && expanded != text)
            argument = expanded is null ? argument with { Text = null }
                : argument with { Text = expanded, Glob = argument.Glob < 0 ? -1 : argument.Glob + expanded.Length - text.Length };
        return Target(argument, directories);
    }

    private static readonly Dictionary<string, PsParameter> ContentParameters = new(StringComparer.Ordinal)
    {
        ["path"] = PsParameter.Path,
        ["filepath"] = PsParameter.Path,
        ["literalpath"] = PsParameter.LiteralPath,
        ["pspath"] = PsParameter.LiteralPath,
        ["lp"] = PsParameter.LiteralPath,
        ["value"] = PsParameter.Value,
        ["inputobject"] = PsParameter.Value,
        ["encoding"] = PsParameter.Value,
        ["filter"] = PsParameter.Value,
        ["include"] = PsParameter.Value,
        ["exclude"] = PsParameter.Value,
        ["credential"] = PsParameter.Value,
        ["stream"] = PsParameter.Value,
        ["width"] = PsParameter.Value,
        ["delimiter"] = PsParameter.Value,
        ["variable"] = PsParameter.Value,
    };

    private void ContentWrite(bool outFile, List<PsToken> tokens, DeviceCwd cwd)
    {
        var targets = new List<PsToken>();
        var positional = false;
        for (var index = 0; index < tokens.Count; index++)
        {
            var token = tokens[index];
            if (token.Kind == PsKind.Comma) continue;
            if (token.IsParameter)
            {
                var (written, attached) = ParameterName(token);
                switch (BindParameter(written, ContentParameters))
                {
                    case PsParameter.Path or PsParameter.LiteralPath:
                        targets.AddRange(ParameterValues(tokens, ref index, attached, token));
                        break;
                    case PsParameter.Value:
                        if (attached is null) ParameterValues(tokens, ref index, null, token);
                        break;
                }
                continue;
            }
            // The first positional is the path (Out-File and Tee-Object: FilePath); later ones are the value or encoding.
            if (!positional && !(outFile && targets.Count > 0)) targets.Add(token);
            positional = true;
        }
        foreach (var target in targets) Write(PowerShellPath(target.Argument with { Glob = -1 }, cwd.Everything));
    }

    private static readonly Dictionary<string, PsParameter> CopyItemParameters = new(StringComparer.Ordinal)
    {
        ["path"] = PsParameter.Path,
        ["literalpath"] = PsParameter.LiteralPath,
        ["pspath"] = PsParameter.LiteralPath,
        ["lp"] = PsParameter.LiteralPath,
        ["destination"] = PsParameter.Destination,
        ["filter"] = PsParameter.Value,
        ["include"] = PsParameter.Value,
        ["exclude"] = PsParameter.Value,
        ["credential"] = PsParameter.Value,
        ["tosession"] = PsParameter.Value,
        ["fromsession"] = PsParameter.Value,
        ["container"] = PsParameter.Switch,
        ["recurse"] = PsParameter.Switch,
        ["force"] = PsParameter.Switch,
        ["passthru"] = PsParameter.Switch,
        ["whatif"] = PsParameter.Switch,
        ["confirm"] = PsParameter.Switch,
    };

    /// <summary>
    /// Copy-Item and Move-Item ([-Path] SOURCE [-Destination] DESTINATION) write their destination and, in a folder (the current
    /// location when it is left out), each source's name in it.
    /// </summary>
    private void CopyItem(List<PsToken> tokens, DeviceCwd cwd)
    {
        var sources = new List<DeviceArg>();
        PsToken? destination = null;
        var named = new HashSet<PsParameter>();
        var positionals = new List<List<PsToken>>();
        for (var index = 0; index < tokens.Count; index++)
        {
            var token = tokens[index];
            if (token.Kind == PsKind.Comma) continue;
            if (token.IsParameter)
            {
                var (written, attached) = ParameterName(token);
                var kind = BindParameter(written, CopyItemParameters);
                switch (kind)
                {
                    case PsParameter.Path or PsParameter.LiteralPath:
                        named.Add(PsParameter.Path);
                        sources.AddRange(ParameterValues(tokens, ref index, attached, token).Select(value =>
                            kind == PsParameter.LiteralPath ? value.Argument with { Glob = -1 } : value.Argument));
                        break;
                    case PsParameter.Destination:
                        named.Add(PsParameter.Destination);
                        destination = ParameterValues(tokens, ref index, attached, token).FirstOrDefault();
                        break;
                    case PsParameter.Value:
                        if (attached is null) ParameterValues(tokens, ref index, null, token);
                        break;
                }
                continue;
            }
            var values = new List<PsToken> { token };
            while (index + 2 < tokens.Count && tokens[index + 1].Kind == PsKind.Comma)
            {
                values.Add(tokens[index + 2]);
                index += 2;
            }
            positionals.Add(values);
        }
        // Positional arguments fill the positions a name did not bind: Path, then Destination.
        var positional = 0;
        if (!named.Contains(PsParameter.Path) && positional < positionals.Count) sources.AddRange(positionals[positional++].Select(value => value.Argument));
        if (!named.Contains(PsParameter.Destination) && positional < positionals.Count) destination = positionals[positional][0];
        var directories = cwd.Everything;
        DeviceTarget? folder = null;
        if (destination is not null)
        {
            if (PowerShellWriteTarget(destination, directories) is not { } resolved) return;
            folder = resolved;
        }
        CopyWrites(folder, destination?.Argument, [.. sources.Select(PowerShellSourceName)], directories);
    }

    /// <summary>A PowerShell source as <see cref="SourceName"/> reads it: a source on another provider has no file name.</summary>
    private static DeviceArg PowerShellSourceName(DeviceArg source) =>
        source.Text is { } text && PowerShellProvider(text, out _) == PsProvider.FileSystem ? source : source with { Text = null };

    /// <summary>A file system path a PowerShell command writes, resolved; null when it is only known at run time or not a file.</summary>
    private DeviceTarget? PowerShellWriteTarget(PsToken token, IReadOnlyList<string>? directories)
    {
        if (token.Splat || token.ScriptBlock || token.Text is not { } text || PowerShellProvider(text, out var path) != PsProvider.FileSystem) return null;
        return PowerShellPath(token.Argument with { Text = path, Glob = -1 }, directories);
    }

    private static readonly Dictionary<string, PsParameter> NewItemParameters = new(StringComparer.Ordinal)
    {
        ["path"] = PsParameter.Path,
        ["pspath"] = PsParameter.Path,
        ["lp"] = PsParameter.Path,
        ["name"] = PsParameter.Name,
        ["itemtype"] = PsParameter.Value,
        ["type"] = PsParameter.Value,
        ["value"] = PsParameter.Value,
        ["target"] = PsParameter.Value,
        ["credential"] = PsParameter.Value,
        ["force"] = PsParameter.Switch,
        ["whatif"] = PsParameter.Switch,
        ["confirm"] = PsParameter.Switch,
    };

    /// <summary>New-Item [-Path] PATH… [-Name NAME]: creates each path, or NAME in each (the current location when no path is given).</summary>
    private void NewItem(List<PsToken> tokens, DeviceCwd cwd)
    {
        var paths = new List<PsToken>();
        PsToken? name = null;
        var positional = false;
        for (var index = 0; index < tokens.Count; index++)
        {
            var token = tokens[index];
            if (token.Kind == PsKind.Comma) continue;
            if (token.IsParameter)
            {
                var (written, attached) = ParameterName(token);
                switch (BindParameter(written, NewItemParameters))
                {
                    case PsParameter.Path:
                        paths.AddRange(ParameterValues(tokens, ref index, attached, token));
                        break;
                    case PsParameter.Name:
                        name = ParameterValues(tokens, ref index, attached, token).FirstOrDefault();
                        break;
                    case PsParameter.Value:
                        if (attached is null) ParameterValues(tokens, ref index, null, token);
                        break;
                }
                continue;
            }
            if (positional) continue;
            positional = true;
            paths.Add(token);
            while (index + 2 < tokens.Count && tokens[index + 1].Kind == PsKind.Comma)
            {
                paths.Add(tokens[index + 2]);
                index += 2;
            }
        }
        var directories = cwd.Everything;
        var folders = paths.Select(path => PowerShellWriteTarget(path, directories)).OfType<DeviceTarget>().ToList();
        if (name is null)
        {
            foreach (var folder in folders) Write(folder);
            return;
        }
        if (name.Text is not { } created) return;
        if (paths.Count == 0) folders.Add(new(".", directories ?? [], false));
        foreach (var folder in folders)
            Write(new(name.Source, [.. folder.Paths.Select(path => Model.Resolve(created, path)).OfType<string>()], false));
    }

    private static readonly Dictionary<string, PsParameter> InvokeCommandParameters = new(StringComparer.Ordinal)
    {
        ["scriptblock"] = PsParameter.Path,
        ["command"] = PsParameter.Path,
        ["filepath"] = PsParameter.LiteralPath,
        ["pspath"] = PsParameter.LiteralPath,
        ["computername"] = PsParameter.Value,
        ["cn"] = PsParameter.Value,
        ["session"] = PsParameter.Value,
        ["argumentlist"] = PsParameter.Value,
        ["args"] = PsParameter.Value,
        ["inputobject"] = PsParameter.Value,
        ["credential"] = PsParameter.Value,
        ["port"] = PsParameter.Value,
        ["applicationname"] = PsParameter.Value,
        ["throttlelimit"] = PsParameter.Value,
        ["configurationname"] = PsParameter.Value,
        ["connectionuri"] = PsParameter.Value,
        ["uri"] = PsParameter.Value,
        ["cu"] = PsParameter.Value,
        ["authentication"] = PsParameter.Value,
        ["certificatethumbprint"] = PsParameter.Value,
        ["sessionoption"] = PsParameter.Value,
        ["jobname"] = PsParameter.Value,
        ["sessionname"] = PsParameter.Value,
        ["hostname"] = PsParameter.Value,
        ["username"] = PsParameter.Value,
        ["keyfilepath"] = PsParameter.Value,
        ["idkeyfilepath"] = PsParameter.Value,
        ["subsystem"] = PsParameter.Value,
        ["connectingtimeout"] = PsParameter.Value,
        ["vmid"] = PsParameter.Value,
        ["vmguid"] = PsParameter.Value,
        ["vmname"] = PsParameter.Value,
        ["containerid"] = PsParameter.Value,
        ["sshconnection"] = PsParameter.Value,
        ["options"] = PsParameter.Value,
        ["asjob"] = PsParameter.Switch,
        ["hidecomputername"] = PsParameter.Switch,
        ["hcn"] = PsParameter.Switch,
        ["indisconnectedsession"] = PsParameter.Switch,
        ["disconnected"] = PsParameter.Switch,
        ["enablenetworkaccess"] = PsParameter.Switch,
        ["nonewscope"] = PsParameter.Switch,
        ["usessl"] = PsParameter.Switch,
        ["allowredirection"] = PsParameter.Switch,
        ["remotedebug"] = PsParameter.Switch,
        ["runasadministrator"] = PsParameter.Switch,
        ["sshtransport"] = PsParameter.Switch,
    };

    /// <summary>
    /// Invoke-Command runs a script block: a literal one was analysed with the statement's blocks, but one only known at run time
    /// (-ScriptBlock $sb, or no literal block among its positional arguments) is unreadable, like iex. -FilePath runs a script.
    /// </summary>
    private void InvokeCommand(List<PsToken> tokens, string display)
    {
        var namedBlock = false;
        PsToken? block = null;
        var file = false;
        var literalBlock = false;
        var positional = false;
        for (var index = 0; index < tokens.Count; index++)
        {
            var token = tokens[index];
            if (token.Kind == PsKind.Comma) continue;
            if (token.IsParameter)
            {
                var (written, attached) = ParameterName(token);
                switch (BindParameter(written, InvokeCommandParameters))
                {
                    case PsParameter.Path:
                        namedBlock = true;
                        block = ParameterValues(tokens, ref index, attached, token).FirstOrDefault();
                        break;
                    case PsParameter.LiteralPath:
                        file = true;
                        ParameterValues(tokens, ref index, attached, token);
                        break;
                    case PsParameter.Value:
                        if (attached is null) ParameterValues(tokens, ref index, null, token);
                        break;
                }
                continue;
            }
            if (token.ScriptBlock) literalBlock = true;
            else positional = true;
        }
        if (namedBlock ? block is not { ScriptBlock: true } : !file && !literalBlock && positional)
            Catastrophe("Runs a PowerShell script block built when the command runs (Invoke-Command), which can't be checked before it runs.", display);
    }

    private static readonly Dictionary<string, PsParameter> StartProcessParameters = new(StringComparer.Ordinal)
    {
        ["filepath"] = PsParameter.Path,
        ["path"] = PsParameter.Path,
        ["pspath"] = PsParameter.Path,
        ["argumentlist"] = PsParameter.LiteralPath,
        ["args"] = PsParameter.LiteralPath,
        ["verb"] = PsParameter.Recurse,
        ["workingdirectory"] = PsParameter.Destination,
        ["credential"] = PsParameter.Value,
        ["windowstyle"] = PsParameter.Value,
        ["redirectstandarderror"] = PsParameter.Value,
        ["redirectstandardinput"] = PsParameter.Value,
        ["redirectstandardoutput"] = PsParameter.Value,
        ["environment"] = PsParameter.Value,
        ["loaduserprofile"] = PsParameter.Switch,
        ["nonewwindow"] = PsParameter.Switch,
        ["passthru"] = PsParameter.Switch,
        ["wait"] = PsParameter.Switch,
        ["usenewenvironment"] = PsParameter.Switch,
        ["whatif"] = PsParameter.Switch,
        ["confirm"] = PsParameter.Switch,
    };

    /// <summary>Start-Process: -Verb RunAs elevates; otherwise the program and its arguments are read as a command.</summary>
    private void StartProcess(List<PsToken> tokens, string display, DeviceCwd cwd, int depth)
    {
        PsToken? program = null;
        var directory = cwd;
        var programArguments = new List<PsToken>();
        var positional = 0;
        for (var index = 0; index < tokens.Count; index++)
        {
            var token = tokens[index];
            if (token.Kind == PsKind.Comma) continue;
            if (token.IsParameter)
            {
                var (written, attached) = ParameterName(token);
                // Path stands for FilePath, LiteralPath for ArgumentList, Recurse for Verb and Destination for WorkingDirectory
                // in this table.
                switch (BindParameter(written, StartProcessParameters))
                {
                    case PsParameter.Path:
                        program = ParameterValues(tokens, ref index, attached, token).FirstOrDefault();
                        break;
                    case PsParameter.LiteralPath:
                        programArguments.AddRange(ParameterValues(tokens, ref index, attached, token));
                        break;
                    case PsParameter.Destination:
                        directory = StartedIn(ParameterValues(tokens, ref index, attached, token) is [var folder, ..]
                            ? PowerShellPath(folder.Argument with { Glob = -1 }, cwd.Current) : null);
                        break;
                    case PsParameter.Recurse:
                        var verb = ParameterValues(tokens, ref index, attached, token).FirstOrDefault();
                        if (verb?.Text is not { } value || value.Equals("runas", StringComparison.OrdinalIgnoreCase))
                            Catastrophe(verb?.Text is null
                                ? "Starts a program with a verb that can't be known before it runs, which could run it with administrator rights."
                                : "Starts a program with administrator rights (Start-Process -Verb RunAs).", display);
                        break;
                    case PsParameter.Value:
                        if (attached is null) ParameterValues(tokens, ref index, null, token);
                        break;
                }
                continue;
            }
            if (positional++ == 0 && program is null) program = token;
            else
            {
                programArguments.Add(token);
                while (index + 2 < tokens.Count && tokens[index + 1].Kind == PsKind.Comma)
                {
                    programArguments.Add(tokens[index + 2]);
                    index += 2;
                }
            }
        }
        if (program is null) return;
        if (program.Text is not { } file)
        {
            // Like & $x: the program, and so what its arguments do, is only known when it runs.
            Catastrophe($"Runs a command whose name is only known when it runs ({program.Source}), so it can't be checked before it runs.", display);
            return;
        }
        var arguments = programArguments.Count == 1 && programArguments[0].Text is { } line
            ? SplitCommandLine(line).Select(DeviceArg.Literal).ToArray()
            : programArguments.Select(token => token.Argument).ToArray();
        if (depth + 1 > MaxDepth)
        {
            Catastrophe($"Nests shells more than {MaxDepth} levels deep, too deep to check before it runs.", display);
            return;
        }
        Native(DeviceShellFamily.PowerShell, NativeName(file, windows: true), arguments, display, display, directory, depth + 1, null);
    }

    /// <summary>Splits a Windows command line into arguments (spaces separate; double quotes group).</summary>
    private static List<string> SplitCommandLine(string line)
    {
        var words = new List<string>();
        var current = new StringBuilder();
        var quoted = false;
        var any = false;
        foreach (var character in line)
        {
            if (character == '"')
            {
                quoted = !quoted;
                any = true;
            }
            else if (!quoted && character is ' ' or '\t')
            {
                if (any || current.Length > 0) words.Add(current.ToString());
                current.Clear();
                any = false;
            }
            else current.Append(character);
        }
        if (any || current.Length > 0) words.Add(current.ToString());
        return words;
    }

    private void InvokeExpression(List<PsToken> tokens, bool piped, string display, bool windowsPowerShell, DeviceCwd cwd, int depth)
    {
        var code = tokens.Where(token => token.Kind != PsKind.Comma)
            .FirstOrDefault(token => !token.IsParameter || !"command".StartsWith(ParameterName(token).Name.ToLowerInvariant(), StringComparison.Ordinal));
        if (code is null && !piped) return;
        if (code?.Text is not { } text)
        {
            Catastrophe("Runs PowerShell code built when the command runs (Invoke-Expression), which can't be checked before it runs.", display);
            return;
        }
        Nested(windowsPowerShell ? DeviceShellFamily.WindowsPowerShell : DeviceShellFamily.PowerShell,
            windowsPowerShell ? "powershell" : "pwsh", text, cwd.Current, depth, display);
    }

    private static readonly string[] PowerShellValueOptions =
    [
        "executionpolicy", "ep", "ex", "windowstyle", "w", "outputformat", "o", "of", "inputformat", "if", "in", "version", "v",
        "psconsolefile", "configurationname", "configurationfile", "settingsfile", "custompipename",
    ];

    /// <summary>
    /// powershell.exe and pwsh command lines: -Command (and its prefixes, with - or /) runs the rest
    /// as PowerShell; -EncodedCommand asks; -File runs a script. A bare first argument is -Command
    /// for Windows PowerShell and -File for pwsh.
    /// </summary>
    private void PowerShellCommandLine(bool windowsPowerShell, IReadOnlyList<DeviceArg> arguments, string display, DeviceCwd cwd, int depth)
    {
        var family = windowsPowerShell ? DeviceShellFamily.WindowsPowerShell : DeviceShellFamily.PowerShell;
        var shell = windowsPowerShell ? "powershell" : "pwsh";
        for (var index = 0; index < arguments.Count; index++)
        {
            var argument = arguments[index];
            if (argument.Text is not { } text)
            {
                Catastrophe($"Runs {shell} with an argument that can't be known before it runs.", display);
                return;
            }
            if (text.Length > 1 && (IsDash(text[0]) || text[0] == '/'))
            {
                if (IsEncodedOption(text))
                {
                    Catastrophe("Runs PowerShell from an encoded command, which can't be read before it runs.", display);
                    return;
                }
                var option = text[1..].ToLowerInvariant();
                var colon = option.IndexOf(':');
                if (colon >= 0) option = option[..colon];
                if (option == "wd" || (option.Length >= 2 && "workingdirectory".StartsWith(option, StringComparison.Ordinal)))
                {
                    DeviceArg? folder = colon >= 0 ? DeviceArg.Literal(text[(colon + 2)..]) : ++index < arguments.Count ? arguments[index] : null;
                    cwd = StartedIn(folder is { } written ? Target(written with { Glob = -1 }, cwd.Current) : null);
                    continue;
                }
                if (option is "c" or "commandwithargs" or "cwa" || (option.Length >= 2 && "command".StartsWith(option, StringComparison.Ordinal)))
                {
                    RunCommandArguments(arguments.Skip(index + 1).ToArray());
                    return;
                }
                if (option is "f" || (option.Length >= 2 && "file".StartsWith(option, StringComparison.Ordinal))) return;
                if (colon < 0 && PowerShellValueOptions.Any(value => value == option || (option.Length >= 2 && value.StartsWith(option, StringComparison.Ordinal))))
                    index++;
                continue;
            }
            if (windowsPowerShell) RunCommandArguments(arguments.Skip(index).ToArray());
            return;
        }

        void RunCommandArguments(IReadOnlyList<DeviceArg> rest)
        {
            if (rest.Count == 0) return;
            if (rest.Any(argument => argument.Text is null))
            {
                Catastrophe($"Runs {shell} -Command with code that can't be known before it runs.", display);
                return;
            }
            var code = string.Join(' ', rest.Select(argument => argument.Text));
            if (code.Trim() == "-")
            {
                Catastrophe($"Runs {shell} with commands read from its input, which can't be checked before it runs.", display);
                return;
            }
            Nested(family, shell, code, cwd.Current, depth, display);
        }
    }

    /// <summary>[System.IO.File]::Delete and [System.IO.Directory]::Delete calls anywhere in PowerShell text.</summary>
    private void StaticDeletes(string code, bool windowsPowerShell, DeviceCwd cwd)
    {
        foreach (Match call in StaticDeleteCall().Matches(code))
        {
            var lexer = new PsLexer(code, paths, windowsPowerShell);
            var argument = lexer.ArgumentAt(call.Index + call.Length, out var end);
            var close = code.IndexOf(')', end);
            var display = code[call.Index..(close < 0 ? code.Length : close + 1)];
            var resolved = DotNetPath(argument, cwd.Everything) ?? new DeviceTarget(display, [], false);
            Delete(resolved.Paths.Count == 0 ? resolved with { Display = display } : resolved,
                folderItself: call.Groups["type"].Value.Equals("Directory", StringComparison.OrdinalIgnoreCase));
        }
    }

    /// <summary>
    /// A path passed to .NET: resolved against the process's directory as written (.NET expands no <c>~</c>); null when
    /// it is not one literal value. The directories a command may run in include the process's own, where it started.
    /// </summary>
    private DeviceTarget? DotNetPath(PsToken? argument, IReadOnlyList<string>? directories) =>
        argument is { Kind: PsKind.Word, ScriptBlock: false, Splat: false, Text: not null } ? Target(argument.Argument with { Glob = -1 }, directories) : null;

    [GeneratedRegex(@"\(\s*(?:Get-Item|gi|New-Object)\s|\[\s*(?:System\s*\.\s*)?IO\s*\.\s*(?<type>FileInfo|DirectoryInfo)\s*\]\s*::\s*new\s*\(",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex FileObject();

    [GeneratedRegex(@"^(?:System\.)?IO\.(?<type>FileInfo|DirectoryInfo)$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex FileObjectType();

    [GeneratedRegex(@"\G\s*\.\s*Delete\s*\(", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex DeleteCallHere();

    /// <summary>
    /// .Delete() on a file or folder object: <c>(Get-Item X).Delete()</c>, <c>[IO.DirectoryInfo]::new(X).Delete($true)</c> or
    /// <c>(New-Object IO.FileInfo X).Delete()</c> deletes X; any other object's .Delete() ($item.Delete()) has a target only
    /// known at run time, so it asks.
    /// </summary>
    private void InstanceDeletes(string code, bool windowsPowerShell, DeviceCwd cwd)
    {
        var placed = new HashSet<int>();
        foreach (Match match in FileObject().Matches(code))
        {
            var lexer = new PsLexer(code, paths, windowsPowerShell);
            List<(PsToken Token, bool Literal)>? items = null;
            DeviceTarget? target = null;
            var directory = match.Groups["type"].Success && match.Groups["type"].Value.Equals("DirectoryInfo", StringComparison.OrdinalIgnoreCase);
            int end;
            if (match.Groups["type"].Success)
            {
                // [IO.FileInfo]::new(X): one argument, then the closing parenthesis.
                var argument = lexer.ArgumentAt(match.Index + match.Length, out end);
                while (end < code.Length && IsBlank(code[end])) end++;
                if (end >= code.Length || code[end] != ')') continue;
                end++;
                target = DotNetPath(argument, cwd.Everything);
            }
            else
            {
                var inner = lexer.CaptureAt(match.Index, out end);
                if (inner is null || new PsLexer(inner, paths, windowsPowerShell).Lex() is not [{ Elements: [var element] }]
                    || element.Tokens is not [{ Text: { } command }, .. var arguments]) continue;
                if (command.Equals("New-Object", StringComparison.OrdinalIgnoreCase))
                {
                    if (NewFileObject(arguments) is not var (type, argument)) continue;
                    directory = type.Equals("DirectoryInfo", StringComparison.OrdinalIgnoreCase);
                    target = DotNetPath(argument, cwd.Everything);
                }
                else
                {
                    var (targets, _, bound) = ItemTargets(arguments);
                    if (bound) items = targets;
                }
            }
            if (DeleteCallHere().Match(code, end) is not { Success: true } call) continue;
            placed.Add(call.Index + call.Length - 1);
            var display = code[match.Index..ArgumentsEnd(code, call.Index + call.Length)];
            // Delete($true) deletes a folder with everything in it.
            var folderItself = directory || code.AsSpan(call.Index + call.Length).TrimStart().Length > 0 && code.AsSpan(call.Index + call.Length).TrimStart()[0] != ')';
            if (items is not null) DeleteItems(items, folderItself, display, cwd);
            else Delete(target is { Paths.Count: > 0 } ? target : new(display, [], false), folderItself);
        }
        foreach (Match call in InstanceDeleteCall().Matches(code))
        {
            if (placed.Contains(call.Index + call.Length - 1)) continue;
            var start = code.LastIndexOfAny([';', '\n', '\r', '|', '{'], Math.Max(0, call.Index - 1)) + 1;
            Delete(new(code[start..ArgumentsEnd(code, call.Index + call.Length)].Trim(), [], false), folderItself: false);
        }
    }

    // New-Object [-TypeName] IO.FileInfo|IO.DirectoryInfo [-ArgumentList] X: the type and its one argument.
    private static (string Type, PsToken Argument)? NewFileObject(IReadOnlyList<PsToken> tokens)
    {
        PsToken? type = null;
        var arguments = new List<PsToken>();
        for (var index = 0; index < tokens.Count; index++)
        {
            var token = tokens[index];
            if (token.Kind == PsKind.Comma) continue;
            if (token.IsParameter)
            {
                var (written, attached) = ParameterName(token);
                var parameter = written.ToLowerInvariant();
                var values = ParameterValues([.. tokens], ref index, attached, token);
                if ("typename".StartsWith(parameter, StringComparison.Ordinal)) type = values.FirstOrDefault();
                else if ("argumentlist".StartsWith(parameter, StringComparison.Ordinal) || parameter == "args") arguments.AddRange(values);
                else return null; // -ComObject, -Property: not a file object
                continue;
            }
            if (type is null) type = token;
            else arguments.Add(token);
        }
        return type?.Text is { } name && FileObjectType().Match(name) is { Success: true } match && arguments is [var argument]
            ? (match.Groups["type"].Value, argument) : null;
    }

    /// <summary>The end of a call's arguments: just past the parenthesis that closes the one before <paramref name="start"/>.</summary>
    private static int ArgumentsEnd(string code, int start)
    {
        var close = code.IndexOf(')', start);
        return close < 0 ? code.Length : close + 1;
    }

    /// <summary>
    /// [scriptblock]::Create(…), $ExecutionContext.InvokeCommand.NewScriptBlock(…) and InvokeScript(…): code from one literal
    /// string is analysed like iex 'code'; code built at run time is unreadable.
    /// </summary>
    private void ScriptBlockCreations(string code, bool windowsPowerShell, DeviceCwd cwd, int depth)
    {
        foreach (Match call in ScriptBlockCreation().Matches(code))
        {
            var argument = new PsLexer(code, paths, windowsPowerShell).ArgumentAt(call.Index + call.Length, out var end);
            while (end < code.Length && IsBlank(code[end])) end++;
            var display = code[call.Index..ArgumentsEnd(code, end)];
            if (argument is { Kind: PsKind.Word, ScriptBlock: false, Splat: false, Text: { } text } && end < code.Length && code[end] == ')')
                Nested(windowsPowerShell ? DeviceShellFamily.WindowsPowerShell : DeviceShellFamily.PowerShell,
                    windowsPowerShell ? "powershell" : "pwsh", text, cwd.Current, depth, display);
            else
                Catastrophe($"Runs PowerShell code built when the command runs ({call.Value.TrimEnd('(', ' ')}), which can't be checked before it runs.", display);
        }
    }
}
