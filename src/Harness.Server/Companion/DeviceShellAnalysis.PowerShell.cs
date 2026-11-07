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
        /// home ($HOME; $env:USERPROFILE on Windows, $env:HOME elsewhere), $env:TEMP and $env:TMP on Windows
        /// to its temp folder (<see cref="DevicePathContext.TempFolder"/>) and $PROFILE to the profile path;
        /// any other value is only known at run time.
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
            if (member is null && paths.Model.IsWindows && name.StartsWith("env:", StringComparison.OrdinalIgnoreCase)
                && paths.TempFolder(name[4..]) is { } temp)
                return temp;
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
            Mention(code, shell);
            return;
        }
        // Exact working directories only for one chain of single commands joined by &&.
        var exact = statements.Skip(1).All(statement => statement.Separator == "&&") && statements.All(statement => statement.Elements.Count == 1);
        var cwd = new DeviceCwd(start, exact);
        PowerShellStatements(statements, windowsPowerShell, cwd, depth, 0);
        StaticDeletes(code, windowsPowerShell, cwd);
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
                    else Mention(nested, windowsPowerShell ? "powershell" : "pwsh");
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
        // Cmdlet and alias names are case-insensitive; a module-qualified name runs the cmdlet.
        var name = NativeName(written, windows: true);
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
            case "set-content" or "add-content" or "out-file":
            case "sc" when windowsPowerShell:
            case "ac" when windows:
                ContentWrite(name == "out-file", tokens, cwd);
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

    private enum PsParameter { Unknown, Path, LiteralPath, Recurse, Value, Switch }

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
        if (!bound && piped)
        {
            Delete(new("the items piped to Remove-Item", [], false), folderItself: false);
            return;
        }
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
            if (paths.Home is { } home) cwd.Change(directory => directory is null ? home : directory);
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
            // The first positional is the path (Out-File: FilePath); later ones are the value or encoding.
            if (!positional && !(outFile && targets.Count > 0)) targets.Add(token);
            positional = true;
        }
        foreach (var target in targets) Write(PowerShellPath(target.Argument with { Glob = -1 }, cwd.Everything));
    }

    private static readonly Dictionary<string, PsParameter> StartProcessParameters = new(StringComparer.Ordinal)
    {
        ["filepath"] = PsParameter.Path,
        ["path"] = PsParameter.Path,
        ["pspath"] = PsParameter.Path,
        ["argumentlist"] = PsParameter.LiteralPath,
        ["args"] = PsParameter.LiteralPath,
        ["verb"] = PsParameter.Recurse,
        ["workingdirectory"] = PsParameter.Value,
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
        var programArguments = new List<PsToken>();
        var positional = 0;
        for (var index = 0; index < tokens.Count; index++)
        {
            var token = tokens[index];
            if (token.Kind == PsKind.Comma) continue;
            if (token.IsParameter)
            {
                var (written, attached) = ParameterName(token);
                // Path stands for FilePath, LiteralPath for ArgumentList and Recurse for Verb in this table.
                switch (BindParameter(written, StartProcessParameters))
                {
                    case PsParameter.Path:
                        program = ParameterValues(tokens, ref index, attached, token).FirstOrDefault();
                        break;
                    case PsParameter.LiteralPath:
                        programArguments.AddRange(ParameterValues(tokens, ref index, attached, token));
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
        Native(DeviceShellFamily.PowerShell, NativeName(file, windows: true), arguments, display, display, cwd, depth + 1, null);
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
        "psconsolefile", "configurationname", "configurationfile", "workingdirectory", "wd", "settingsfile", "custompipename",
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
            var resolved = argument is { Kind: PsKind.Word, ScriptBlock: false, Splat: false, Text: not null }
                ? PowerShellPath(argument.Argument with { Glob = -1 }, cwd.Everything)
                : new DeviceTarget(display, [], false);
            Delete(resolved.Paths.Count == 0 ? resolved with { Display = display } : resolved,
                folderItself: call.Groups["type"].Value.Equals("Directory", StringComparison.OrdinalIgnoreCase));
        }
    }
}
