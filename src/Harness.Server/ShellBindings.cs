/// <summary>
/// What one parsed command line or script knows statically about its variables and functions,
/// for resolving computed command names (docs/execution.md "Deny rules").
/// </summary>
/// <remarks>
/// Constant propagation is deliberately conservative. A variable resolves only from straight-line
/// assignments that are direct statements of the program (<c>name=value</c>, or <c>export</c>,
/// <c>readonly</c>, <c>declare</c>/<c>typeset</c>/<c>local</c> with at most <c>-r</c>, <c>-x</c>,
/// <c>-g</c>). A use takes the last such assignment before it; inside a function body all such
/// assignments must agree and precede the function definition. Any other write anywhere in the
/// text invalidates the name: an assignment inside a list, loop, conditional, subshell or function, or in the
/// background, <c>read</c>, <c>mapfile</c>/<c>readarray</c>, <c>getopts</c>, <c>printf -v</c>, <c>wait -p</c>, <c>let</c>,
/// arithmetic, <c>${name:=…}</c>, <c>unset</c>, <c>export -n</c>, arrays and
/// declarations with other attributes, also when run through <c>command</c>, <c>builtin</c> or <c>time</c>
/// or named by a variable that resolves to them. Words are read after quote removal (<c>"eval"</c>,
/// <c>\eval</c>, <c>read "x"</c>). <c>eval</c>, <c>source</c>/<c>.</c>, <c>trap</c>, a <c>mapfile -C</c>
/// callback, a nameref, or a name or option of these builtins only known at run time, anywhere,
/// disables propagation for the whole text. Values may themselves be partially known
/// (<c>dir="$(pwd)"</c>, <c>tool="$dir/bin/x"</c>): unknown parts stay unknown.
/// The variable of <c>for name in words</c> is each of the words inside the loop's body, when all of them are literal
/// and nothing else can write the name while the body runs (<see cref="LoopOf"/>); elsewhere it is unknown.
/// </remarks>
internal sealed partial class ShellBindings
{
    private const int MaxResolutionDepth = 8;
    private static readonly HashSet<string> ArithmeticKinds = new(StringComparer.Ordinal)
    {
        "binary_expression", "unary_expression", "postfix_expression", "ternary_expression", "parenthesized_expression"
    };

    private readonly BashSyntaxTree _tree;
    internal AnalysisBudget Budget { get; }
    private readonly int[] _function;
    // Set while the constructor runs, and by ChangesKnown.
    private bool _disabled;
    // Commands whose builtin is named by a run-time value, until SettleComputedNames resolves them.
    private readonly HashSet<int> _computed = [];
    private readonly HashSet<string> _invalid = new(StringComparer.Ordinal);
    // Names that were made read-only: a later assignment fails, and the shell may go on with the old value.
    private readonly HashSet<string> _readonly = new(StringComparer.Ordinal);
    // The for and select loops over each name, and the words of those whose variable has only those values in the body.
    private readonly Dictionary<string, List<int>> _loops = new(StringComparer.Ordinal);
    private readonly Dictionary<int, ShellWord[]> _loopWords = [];
    // Each assignment's end, where its value starts to apply, in text order.
    private readonly Dictionary<string, List<(int End, int Value, bool Always)>> _definitions = new(StringComparer.Ordinal);
    // The commands with assignments in front (FOO=1 cmd), each with its name (null when that is known only at run time).
    private readonly List<(int Node, string? Name)> _assigningCommands = [];
    private readonly Dictionary<string, List<int>> _functions = new(StringComparer.Ordinal);
    private readonly Dictionary<int, List<int>> _deferred = [];
    private readonly HashSet<int> _positionalChangers = [];

    private ShellBindings(BashSyntaxTree tree, AnalysisBudget budget)
    {
        _tree = tree;
        Budget = budget;
        _function = new int[tree.Count];
        for (var node = 0; node < tree.Count; node++)
        {
            var parent = tree.Parent(node);
            _function[node] = parent < 0 ? -1 : tree.Kind(parent) == "function_definition" ? parent : _function[parent];
        }
        // The shell joins what a line continuation splits (x=g\⏎it, $x\⏎y), but the grammar reads two words or names.
        _disabled = JoinedLines().IsMatch(System.Text.Encoding.UTF8.GetString(tree.Source));
        for (var node = 0; node < tree.Count; node++)
        {
            switch (tree.Kind(node))
            {
                case "variable_assignment":
                    Assignment(node);
                    break;
                case "declaration_command":
                    Declaration(node, ref _disabled);
                    break;
                case "unset_command":
                    // The grammar reads x[0] as two words.
                    foreach (var word in BashCommandAnalyzer.JoinedWords(tree, tree.NamedChildren(node)))
                        Invalidate(CommandWord.Of(BashCommandAnalyzer.EvaluateWord(tree, word)), ref _disabled);
                    break;
                case "for_statement":
                    if (tree.ChildByField(node, "variable") is not { } variable) break;
                    (_loops.TryGetValue(tree.Text(variable), out var loops) ? loops : _loops[tree.Text(variable)] = []).Add(node);
                    if (LoopWords(node) is { } words) _loopWords[node] = words;
                    break;
                case "variable_name" when ArithmeticKinds.Contains(tree.Kind(tree.Parent(node))):
                    _invalid.Add(tree.Text(node));
                    break;
                case "expansion":
                    if (tree.Children(node).Any(child => tree.Field(child) == "operator" && tree.Text(child) is "=" or ":=" or "::="))
                    {
                        foreach (var child in tree.NamedChildren(node).Where(child => tree.Kind(child) == "variable_name"))
                            _invalid.Add(tree.Text(child));
                        if (tree.Children(node).Any(child => tree.Text(child) == "!")) _disabled = true; // ${!n:=x} sets what n names.
                    }
                    break;
                case "function_definition":
                    if (tree.ChildByField(node, "name") is { } name)
                        (_functions.TryGetValue(tree.Text(name), out var list) ? list : _functions[tree.Text(name)] = []).Add(node);
                    break;
                case "command":
                    Command(node, ref _disabled);
                    break;
            }
        }
        foreach (var (node, name) in _assigningCommands)
            if (name is null || SpecialBuiltins.Contains(name) || _functions.ContainsKey(name)) InvalidateAssignments(node);
        foreach (var same in _loops.Values)
        {
            // Another loop over the name writes it while a body runs only from inside it, or from a function it calls.
            var inFunctions = same.Count(loop => _function[loop] >= 0);
            for (var index = 0; index < same.Count; index++)
                if (inFunctions > (_function[same[index]] >= 0 ? 1 : 0)
                    || index + 1 < same.Count && tree.StartByte(same[index + 1]) < tree.EndByte(same[index])) _loopWords.Remove(same[index]);
        }
        SettleComputedNames();
    }

    [System.Text.RegularExpressions.GeneratedRegex("[A-Za-z_][A-Za-z0-9_]*")]
    private static partial System.Text.RegularExpressions.Regex Identifier();

    [System.Text.RegularExpressions.GeneratedRegex(@"[^\s;&|(]\\\n\S")]
    private static partial System.Text.RegularExpressions.Regex JoinedLines();

    internal static ShellBindings Build(BashSyntaxTree tree, AnalysisBudget budget) => new(tree, budget);

    /// <summary>The nearest enclosing function definition, or -1 at the program level.</summary>
    internal int FunctionOf(int node) => _function[node];

    internal bool IsFunction(string name) => _functions.ContainsKey(name);
    internal IReadOnlyList<int> FunctionDefinitions(string name) => _functions.TryGetValue(name, out var list) ? list : [];
    internal IEnumerable<int> AllFunctions => _functions.Values.SelectMany(list => list);

    /// <summary>Commands of a function body that use its positional parameters; analysed per call.</summary>
    internal IReadOnlyList<int> DeferredCommands(int function) => _deferred.TryGetValue(function, out var list) ? list : [];
    internal bool IsDeferred(int command) => _function[command] >= 0 && _deferred.TryGetValue(_function[command], out var list) && list.Contains(command);

    /// <summary>Whether <c>shift</c> or <c>set</c> with operands can change the positional parameters of this level.</summary>
    internal bool ChangesPositional(int function) => _positionalChangers.Contains(function);

    private void Assignment(int node)
    {
        var tree = _tree;
        var nameNode = tree.ChildByField(node, "name");
        if (nameNode is null) return;
        var parent = tree.Parent(node);
        if (tree.Kind(parent) == "command") return; // FOO=1 cmd: the command's environment only, but see SpecialBuiltins.
        if (tree.Kind(nameNode.Value) != "variable_name")
        {
            // a[0]=x: an array element.
            foreach (var child in tree.NamedChildren(nameNode.Value).Where(child => tree.Kind(child) == "variable_name"))
                _invalid.Add(tree.Text(child));
            return;
        }
        var name = tree.Text(nameNode.Value);
        var value = tree.ChildByField(node, "value");
        var appending = tree.Children(node).Any(child => !tree.IsNamed(child) && tree.Text(child) == "+=");
        if (IsStatement(node) && !appending && (value is null || tree.Kind(value.Value) != "array"))
            (_definitions.TryGetValue(name, out var list) ? list : _definitions[name] = []).Add((tree.EndByte(node), value ?? -1, AlwaysRuns(node)));
        else if (tree.Kind(parent) == "declaration_command" && IsStatement(parent) && !appending
                 && (value is null || tree.Kind(value.Value) != "array"))
            return; // Recorded by Declaration once its attributes are known.
        else
            _invalid.Add(name);
    }

    private void Declaration(int node, ref bool disabled)
    {
        var tree = _tree;
        if (!Budget.Spend(Length(node))) return; // The text is refused then.
        var keyword = tree.Children(node).FirstOrDefault(child => !tree.IsNamed(child));
        var attributesAllowed = true;
        var makesReadonly = keyword != 0 && tree.Text(keyword) == "readonly";
        foreach (var child in tree.NamedChildren(node))
        {
            if (tree.Kind(child) is "variable_name" or "variable_assignment") continue;
            // Quotes and expansions are removed before the builtin reads its words: "-n" is an option and "x=rm" sets x.
            var word = CommandWord.Of(BashCommandAnalyzer.EvaluateWord(tree, child));
            var option = word.Prefix;
            if (option.Length < 2 || option[0] is not ('-' or '+'))
            {
                Invalidate(word, ref disabled);
                continue;
            }
            if (!word.Literal) disabled = true; // The rest of the options is only known at run time.
            if (option.AsSpan(1).Contains('n') && keyword != 0 && tree.Text(keyword) is "declare" or "typeset" or "local") disabled = true;
            if (option.AsSpan(1).IndexOfAnyExcept("rxg") >= 0) attributesAllowed = false;
            makesReadonly |= option.AsSpan(1).Contains('r');
        }
        var topLevel = IsStatement(node) && (keyword == 0 || tree.Text(keyword) != "local"); // Fails outside a function.
        foreach (var child in tree.NamedChildren(node))
        {
            if (tree.Kind(child) == "variable_name")
            {
                // A bare declaration keeps the value at the program level; local shadows it. Read-only before any assignment
                // here, the name may keep a value from the environment.
                if (!topLevel || !attributesAllowed || makesReadonly && !_definitions.ContainsKey(tree.Text(child))) _invalid.Add(tree.Text(child));
                if (makesReadonly) _readonly.Add(tree.Text(child));
                continue;
            }
            if (tree.Kind(child) != "variable_assignment" || tree.ChildByField(child, "name") is not { } name) continue;
            var text = tree.Text(name);
            if (makesReadonly) _readonly.Add(text);
            var value = tree.ChildByField(child, "value");
            var valid = topLevel && attributesAllowed && tree.Kind(name) == "variable_name"
                && (value is null || tree.Kind(value.Value) != "array" && !ListsBraces(value.Value))
                && !tree.Children(child).Any(token => !tree.IsNamed(token) && tree.Text(token) == "+=");
            // export x=a y=$x: the shell expands every word before the builtin sets a variable.
            if (valid) (_definitions.TryGetValue(text, out var list) ? list : _definitions[text] = []).Add((tree.EndByte(node), value ?? -1, AlwaysRuns(node)));
            else _invalid.Add(text);
        }
    }

    /// <summary>A statement of the program that this shell runs itself: in the background (<c>x=1 &amp;</c>) another process does.</summary>
    private bool IsStatement(int node) => _tree.Parent(node) == _tree.Root
        && _tree.Source.AsSpan(_tree.EndByte(node)).TrimStart(" \t"u8) is not [(byte)'&' or (byte)'\\', ..];

    /// <summary>
    /// Whether a statement has run once the shell reads a later line. After an expansion error (<c>$((1/0))</c>) or an
    /// assignment to a read-only variable, bash skips the rest of the line and goes on with the next.
    /// </summary>
    private bool AlwaysRuns(int statement)
    {
        var before = _tree.Source.AsSpan(0, _tree.StartByte(statement)).TrimEnd(" \t"u8);
        return (before.IsEmpty || before[^1] == '\n' && !before.EndsWith("\\\n"u8))
            && !OwnNodes(statement).Any(node => _tree.Kind(node) is "arithmetic_expansion" or "subscript"
                || _tree.Kind(node) == "expansion" && _tree.Children(node).Any(child => _tree.Field(child) == "operator"
                    && _tree.Text(child) is not (":-" or "-" or ":+" or "+" or "#" or "##" or "%" or "%%")));
    }

    /// <summary>The nodes of a word or statement, without those inside <c>$(…)</c>, which another shell runs.</summary>
    private IEnumerable<int> OwnNodes(int root)
    {
        var inner = 0;
        for (var node = root; node < _tree.Count && _tree.StartByte(node) < _tree.EndByte(root); node++)
        {
            if (_tree.StartByte(node) < inner) continue;
            if (_tree.Kind(node) is "command_substitution" or "process_substitution") inner = _tree.EndByte(node);
            else yield return node;
        }
    }

    // In a POSIX shell (sh, or bash after set -o posix) an assignment in front of one of these outlives it; before bash 5
    // also one in front of a function.
    private static readonly HashSet<string> SpecialBuiltins = new(StringComparer.Ordinal)
    {
        ":", ".", "break", "continue", "eval", "exec", "exit", "export", "readonly", "return", "set", "shift", "source", "times", "trap", "unset"
    };

    // Variables that the shell itself writes: the last argument of each command, the default target of a builtin, …
    private static bool IsShellOwned(string name) =>
        name is "_" or "REPLY" or "MAPFILE" or "FUNCNAME" or "PWD" or "OLDPWD" or "DIRSTACK" || name.StartsWith("BASH", StringComparison.Ordinal);

    /// <summary>The words of <c>for name in words</c> when each is literal text that the shell takes as it is; null otherwise.</summary>
    private ShellWord[]? LoopWords(int node)
    {
        var tree = _tree;
        var children = tree.Children(node).ToArray();
        // select also assigns REPLY and leaves the variable empty for a wrong answer; without `in` a loop takes $@.
        if (children is not [var keyword, ..] || tree.Text(keyword) != "for"
            || tree.ChildByField(node, "body") is not { } body || !Budget.Spend(tree.StartByte(body) - tree.StartByte(node))
            || children.FirstOrDefault(child => !tree.IsNamed(child) && tree.Text(child) == "in") is not (> 0 and var list)) return null;
        var values = children.Where(child => tree.Field(child) == "value").ToArray();
        var read = tree.EndByte(list);
        foreach (var value in values.Append(body))
        {
            // Anything between the words that the grammar did not read as one is not understood.
            var between = System.Text.Encoding.UTF8.GetString(tree.Source.AsSpan(read..tree.StartByte(value))).Replace("\\\n", "", StringComparison.Ordinal);
            if (between.AsSpan().IndexOfAnyExcept(value == body ? " \t\n;" : " \t") >= 0) return null;
            read = tree.EndByte(value);
        }
        var words = BashCommandAnalyzer.JoinedWords(tree, values).Select(word => BashCommandAnalyzer.EvaluateWord(tree, word)).ToArray();
        return words.Length > 0 && words.All(word => word.IsLiteral
            && !word.Parts.Any(part => !part.Quoted && part.Text.AsSpan().IndexOfAny("*?[{(~") >= 0)) ? words : null;
    }

    // declare x={a,b} is declare x=a x=b; a plain assignment keeps the braces.
    private bool ListsBraces(int value) =>
        BashCommandAnalyzer.EvaluateWord(_tree, value).Parts.Any(part => part is { Dynamic: false, Quoted: false } && part.Text.Contains('{'));

    // One word of a simple command after quote removal: its text up to the first run-time part, whether that is all of it, and
    // whether a run-time part can split it into several words.
    private readonly record struct CommandWord(string Prefix, bool Literal, bool Splits = false)
    {
        internal string? Text => Literal ? Prefix : null;

        internal static CommandWord Of(ShellWord word)
        {
            var prefix = new System.Text.StringBuilder();
            foreach (var part in word.Parts)
            {
                // "$@" and "${a[@]}" are several words although they are quoted.
                if (part.Dynamic)
                    return new(prefix.ToString(), false, word.Source.Contains('@') || word.Parts.Any(other => other is { Dynamic: true, Quoted: false }));
                prefix.Append(part.Text);
            }
            return new(prefix.ToString(), true);
        }
    }

    private void Command(int node, ref bool disabled)
    {
        var tree = _tree;
        if (!Budget.Spend(Length(node))) return; // The text is refused then.
        // After a redirect the grammar takes the next line for the command (x=1 2>file ⏎ cmd), so x can be this shell's own.
        if (tree.Children(node).Select(tree.Field).FirstOrDefault(field => field is "redirect" or "name") == "redirect")
            InvalidateAssignments(node);
        // Quotes and escapes removed, as bash and the analyser read them: "eval" and \eval are eval.
        var words = BashCommandAnalyzer.CommandWords(tree, node)
            .Select(word => CommandWord.Of(BashCommandAnalyzer.EvaluateWord(tree, word))).ToList();
        if (words.Count == 0) return;
        if (tree.Children(node).Any(child => tree.Kind(child) == "variable_assignment")) _assigningCommands.Add((node, words[0].Text));
        if (!Effects(node, words, ref disabled)) _computed.Add(node);
        if (_function[node] >= 0 && UsesPositional(node))
            (_deferred.TryGetValue(_function[node], out var list) ? list : _deferred[_function[node]] = []).Add(node);
    }

    /// <summary>
    /// What a simple command does to this shell's variables, from its words. False when the builtin it runs is named by a
    /// run-time value; <see cref="SettleComputedNames"/> then resolves it once every literal command has been seen.
    /// </summary>
    private bool Effects(int node, IReadOnlyList<CommandWord> words, ref bool disabled)
    {
        var index = 0;
        // `command`, `builtin` and `time` run the builtin they name in this shell, with its effects on variables.
        // Their own options are skipped; `command -v eval` only looks a name up, and disabling for it is conservative.
        while (words[index].Text is "command" or "builtin" or "time" or "!" || AssignedName(words[index]) is not null)
        {
            // time x=1 assigns x like x=1, but the grammar reads an argument of time.
            if (AssignedName(words[index]) is { } assigned) _invalid.Add(assigned);
            var next = index + 1;
            while (next < words.Count && words[next] is { Literal: true, Prefix: { Length: > 1 } option } && option[0] == '-') next++;
            if (next >= words.Count) return true;
            index = next;
        }
        if (words[index].Text is not { } name) return false;
        var arguments = words.Skip(index + 1).ToArray();
        switch (name)
        {
            // Each runs shell code in this shell: a trap handler at a signal, a DEBUG or RETURN point, or exit.
            case "eval" or "source" or "." or "trap":
                disabled = true;
                break;
            case "declare" or "typeset" or "local" or "readonly" or "export":
                // As a builtin's operands, not the declaration syntax (Declaration): every name it sets is unknown after it.
                foreach (var argument in arguments)
                {
                    if (argument.Prefix.Length > 1 && argument.Prefix[0] is '-' or '+')
                    {
                        if (name is "declare" or "typeset" or "local" && argument.Prefix.AsSpan(1).Contains('n')) disabled = true;
                        continue;
                    }
                    Invalidate(argument, ref disabled);
                }
                break;
            case "read":
                // -a NAME (or -aNAME) is the array it fills; its other value options name nothing. Operands are names.
                if (Parse(arguments, "adinNptu") is not var (options, operands)) disabled = true;
                else
                {
                    foreach (var (letter, value) in options) if (letter == 'a' && value is { } array) Invalidate(array, ref disabled);
                    foreach (var operand in operands) Invalidate(operand, ref disabled);
                }
                break;
            case "mapfile" or "readarray":
                // The first operand is the array; a -C callback runs shell code in this shell.
                if (Parse(arguments, "dnOsuCc") is not var (callbacks, filled) || callbacks.Any(option => option.Letter == 'C')) disabled = true;
                else if (filled.Length > 0) Invalidate(filled[0], ref disabled);
                break;
            case "printf" or "wait":
                // printf -v NAME and wait -p NAME assign NAME.
                if (Parse(arguments, name == "printf" ? "v" : "p") is not var (targets, _)) disabled = true;
                else foreach (var (_, value) in targets) if (value is { } target) Invalidate(target, ref disabled);
                break;
            case "unset":
                if (Parse(arguments, "") is not var (_, unset)) disabled = true;
                else foreach (var operand in unset) Invalidate(operand, ref disabled);
                break;
            case "getopts":
                // getopts OPTSTRING NAME [ARGS]: NAME, OPTARG and OPTIND change; a run-time word before NAME may move it.
                if (arguments.Take(2).Any(argument => !argument.Literal)) disabled = true;
                else if (arguments.Length > 1) Invalidate(arguments[1], ref disabled);
                _invalid.Add("OPTARG");
                _invalid.Add("OPTIND");
                break;
            case "let":
                // Arithmetic assigns numbers only, so a run-time part cannot turn a name into a command; each name may change.
                foreach (var argument in arguments)
                    foreach (System.Text.RegularExpressions.Match identifier in Identifier().Matches(argument.Prefix)) _invalid.Add(identifier.Value);
                break;
            case "shift":
                _positionalChangers.Add(_function[node]);
                break;
            case "set":
                {
                    // set -euo pipefail only sets options; any other operand (or --) replaces $@.
                    for (var position = 0; position < arguments.Length; position++)
                    {
                        var argument = arguments[position].Text;
                        if (argument is { Length: > 1 } && argument[0] is '-' or '+' && argument != "--")
                        {
                            if (argument.AsSpan(1).Contains('o')) position++;
                            continue;
                        }
                        _positionalChangers.Add(_function[node]);
                        break;
                    }
                    break;
                }
        }
        return true;
    }

    /// <summary>
    /// A builtin's options and operands, read as its getopt does: each letter of <paramref name="valueOptions"/> takes the rest of
    /// its word, or else the next word; <c>--</c> or the first non-option ends the options. Null when a word that may be an option
    /// is only known at run time, so what it sets is unknown. A value option without its value has a null value.
    /// </summary>
    private static (List<(char Letter, CommandWord? Value)> Options, CommandWord[] Operands)? Parse(CommandWord[] arguments, string valueOptions)
    {
        var options = new List<(char Letter, CommandWord? Value)>();
        var position = 0;
        for (; position < arguments.Length; position++)
        {
            var word = arguments[position];
            if (word is { Literal: true, Prefix: "--" }) { position++; break; }
            if (!word.Literal && word.Prefix is "" or "-") return null;
            if (word.Prefix.Length < 2 || word.Prefix[0] != '-') break;
            var valued = false;
            for (var letter = 1; letter < word.Prefix.Length && !valued; letter++)
            {
                options.Add((word.Prefix[letter], null));
                if (valueOptions.IndexOf(word.Prefix[letter]) < 0) continue;
                valued = true;
                options[^1] = (word.Prefix[letter], letter + 1 < word.Prefix.Length || !word.Literal
                    ? new CommandWord(word.Prefix[(letter + 1)..], word.Literal)
                    : ++position < arguments.Length ? arguments[position] : null);
            }
            // The rest of a cluster that is only known at run time could be any option.
            if (!valued && !word.Literal) return null;
        }
        return (options, arguments[Math.Min(position, arguments.Length)..]);
    }

    private void InvalidateAssignments(int command)
    {
        foreach (var assignment in _tree.Children(command).Where(child => _tree.Kind(child) == "variable_assignment"))
            if (_tree.ChildByField(assignment, "name") is { } name) Invalidate(new(_tree.Text(name), true), ref _disabled);
    }

    /// <summary>
    /// Invalidates the variable an operand names (<c>x</c>, <c>x=value</c> or <c>x[0]</c>). An operand whose name is only
    /// known at run time, or that is a brace list or pattern, may name any variable, so it disables propagation.
    /// </summary>
    private void Invalidate(CommandWord operand, ref bool disabled)
    {
        if (AssignedName(operand) is { } assigned) _invalid.Add(assigned);
        else if (!operand.Literal || operand.Prefix.AsSpan().IndexOfAny("{*?[") >= 0) disabled = true;
        else _invalid.Add(operand.Prefix);
        if (operand.Splits) disabled = true; // command export z=$x, with a blank and another name in x.
    }

    /// <summary>The name in front of the <c>=</c>, <c>+=</c> or <c>[</c> of a word, or null.</summary>
    private static string? AssignedName(CommandWord word)
    {
        var length = Identifier().Match(word.Prefix) is { Success: true, Index: 0 } name ? name.Length : 0;
        return length > 0 && length < word.Prefix.Length && word.Prefix[length] is '=' or '+' or '[' ? word.Prefix[..length] : null;
    }

    // A command whose builtin is named by a variable (c=eval; $c 'x=rm'; or builtin "$c" …) has the effects of the builtin the
    // variable resolves to. Effects only invalidate or disable, never define, so repeating until no further name resolves
    // reaches the same result in any order; a name that does not resolve leaves its command opaque to the analyser.
    private void SettleComputedNames()
    {
        var tree = _tree;
        for (var changed = true; changed && !_disabled;)
        {
            changed = false;
            foreach (var node in _computed.ToArray())
            {
                var written = BashCommandAnalyzer.CommandWords(tree, node);
                var settled = true;
                foreach (var loops in LoopValues(written[0]))
                {
                    if (!Budget.Spend(Length(node) + 32L)) return; // The text is refused then.
                    ShellWordResolver resolver = new(this, null, -2, ResolveVariables: true, Loops: loops);
                    var words = written.SelectMany(word => BashCommandAnalyzer.KnownWords(tree, word, resolver)).Select(CommandWord.Of).ToArray();
                    settled &= words.Length > 0 && Effects(node, words, ref _disabled);
                }
                if (!settled) continue;
                _computed.Remove(node);
                changed = true;
            }
        }
    }

    /// <summary>
    /// Whether a command that only a call's parameters name (<c>f() { "$@"; }; f read x</c>) changes a variable or parameter that
    /// this text could resolve, given its words in that call.
    /// </summary>
    internal bool ChangesKnown(int command, IReadOnlyList<ShellWord> words)
    {
        if (!_computed.Contains(command) || !Budget.Spend(_definitions.Count + _loops.Count)) return false; // Without budget the text is refused.
        CommandWord[] run = [.. words.SelectMany(word => word.Resolved ?? [word]).Select(CommandWord.Of)];
        if (run.Length == 0) return false;
        var before = Known();
        Effects(command, run, ref _disabled);
        return Known() != before;

        (int Names, int Parameters) Known() =>
            (_disabled ? 0 : _definitions.Keys.Concat(_loops.Keys).Count(name => !_invalid.Contains(name)), _positionalChangers.Count);
    }

    /// <summary>Whether a command refers to $@, $*, $# or $1…, which depend on how it is invoked.</summary>
    private bool UsesPositional(int command)
    {
        var tree = _tree;
        var end = tree.EndByte(command);
        for (var node = command + 1; node < tree.Count && tree.StartByte(node) < end; node++)
        {
            if (tree.Kind(node) is not ("simple_expansion" or "expansion")) continue;
            foreach (var child in tree.NamedChildren(node))
                if (tree.Kind(child) == "special_variable_name" && tree.Text(child) is "@" or "*" or "#"
                    || tree.Kind(child) == "variable_name" && tree.Text(child).All(char.IsAsciiDigit))
                    return true;
        }
        return false;
    }

    /// <summary>
    /// The statically known value of <paramref name="name"/> where <paramref name="use"/> reads it,
    /// or null when it is unknown (unassigned, environment-provided or invalidated).
    /// </summary>
    internal ShellWord? Resolve(string name, int use, int depth = 0)
    {
        if (_disabled || depth >= MaxResolutionDepth || Budget.Exhausted || _invalid.Contains(name) || _loops.ContainsKey(name)
            || IsShellOwned(name) || !_definitions.TryGetValue(name, out var definitions)
            || definitions.Count > 1 && _readonly.Contains(name)) return null;
        var function = _function[use];
        int definition;
        if (function < 0)
        {
            var last = LastBefore(definitions, _tree.StartByte(use));
            if (last < 0 || !Ran(definitions[last], use)) return null;
            definition = definitions[last].Value;
        }
        else
        {
            // A function may run whenever it is called: only one agreed value, assigned before it is defined.
            if (_tree.StartByte(function) < definitions[0].End || !Ran(definitions[0], function) || !Budget.Spend(definitions.Sum(item => Length(item.Value) + 1L))) return null;
            if (definitions.Select(item => item.Value < 0 ? "" : _tree.Text(item.Value)).Distinct(StringComparer.Ordinal).Count() != 1) return null;
            definition = definitions[0].Value;
        }
        if (definition < 0) return ShellWord.FromLiteral("");
        if (!Budget.Spend(Length(definition))) return null;
        return BashCommandAnalyzer.EvaluateWord(_tree, definition,
            new ShellWordResolver(this, null, -2, depth + 1, ResolveVariables: true));

        bool Ran((int End, int Value, bool Always) definition, int before) =>
            definition.Always || !_tree.Source.AsSpan(definition.End.._tree.StartByte(before)).Contains((byte)'\n');
    }

    /// <summary>
    /// The loop whose words are the values of <paramref name="name"/> where <paramref name="use"/> reads it, or null when
    /// it may have another value: outside the loop's body, or in a function, which can run after the loop.
    /// </summary>
    internal int? LoopOf(string name, int use)
    {
        if (_disabled || _invalid.Contains(name) || IsShellOwned(name) || !_loops.ContainsKey(name)) return null;
        for (int node = use, parent = _tree.Parent(use); parent >= 0 && _tree.Kind(parent) != "function_definition"; node = parent, parent = _tree.Parent(node))
        {
            if (!Budget.Spend(1)) return null;
            if (_tree.Kind(parent) == "for_statement" && _tree.ChildByField(parent, "variable") is { } variable && _tree.Text(variable) == name)
                return _tree.Field(node) == "body" && _loopWords.ContainsKey(parent) ? parent : null;
        }
        return null;
    }

    /// <summary>
    /// The values that loops give the variables of a command's name, one set for each combination of their words; a name
    /// without such a variable has one empty set.
    /// </summary>
    internal IEnumerable<IReadOnlyDictionary<int, ShellWord>> LoopValues(int[] name)
    {
        IEnumerable<Dictionary<int, ShellWord>> sets = [[]];
        if (_loops.Count == 0 || Budget.Exhausted) return sets;
        var found = new HashSet<int>();
        foreach (var part in name)
            foreach (var node in OwnNodes(part))
                if (_tree.Kind(node) is "simple_expansion" or "expansion" && BashCommandAnalyzer.ExpandedName(_tree, node) is (var variable, false)
                    && LoopOf(variable, node) is { } loop && found.Add(loop))
                    sets = sets.SelectMany(set => _loopWords[loop].Select(word => new Dictionary<int, ShellWord>(set) { [loop] = word }));
        return sets;
    }

    private long Length(int value) => value < 0 ? 0 : _tree.EndByte(value) - _tree.StartByte(value);

    /// <summary>The index of the last definition that ends at or before <paramref name="offset"/>, or -1.</summary>
    private static int LastBefore(List<(int End, int Value, bool Always)> definitions, int offset)
    {
        int low = 0, high = definitions.Count;
        while (low < high)
        {
            var middle = (low + high) / 2;
            if (definitions[middle].End <= offset) low = middle + 1;
            else high = middle;
        }
        return low - 1;
    }

    /// <summary>Whether IFS may differ from its default anywhere in this text.</summary>
    internal bool FieldSeparatorChanged => _invalid.Contains("IFS") || _definitions.ContainsKey("IFS") || _loops.ContainsKey("IFS") || _disabled;
}

/// <summary>
/// The characters one analysis may still read. A short text can ask for any number of them: a variable can hold others
/// several times, a function can be called again, and substitutions nest. A text that needs more is refused.
/// </summary>
internal sealed class AnalysisBudget(long characters)
{
    private const int ReadCost = 16; // What a word costs besides its characters.

    internal bool Exhausted => characters < 0;

    internal bool Spend(long count, int words = 1) => characters >= 0 && (characters -= count + (long)words * ReadCost) >= 0;
}

/// <summary>How words are evaluated: optional constant propagation and positional parameters.</summary>
/// <param name="Positional">The bound positional parameters, or null when unknown.</param>
/// <param name="PositionalOwner">The function whose parameters they are (-1: the program; -2: never applies).</param>
/// <param name="Loops">The word each loop's variable has now (<see cref="ShellBindings.LoopValues"/>).</param>
internal sealed record ShellWordResolver(ShellBindings Bindings, IReadOnlyList<ShellWord>? Positional, int PositionalOwner,
    int Depth = 0, bool ResolveVariables = false, IReadOnlyDictionary<int, ShellWord>? Loops = null)
{
    internal ShellWord? Variable(string name, int use) => !ResolveVariables ? null
        : Bindings.LoopOf(name, use) is { } loop ? Loops?.GetValueOrDefault(loop) : Bindings.Resolve(name, use, Depth);

    internal IReadOnlyList<ShellWord>? PositionalAt(int use) =>
        Positional is not null && Bindings.FunctionOf(use) == PositionalOwner ? Positional : null;
}
