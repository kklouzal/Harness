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
/// text invalidates the name: an assignment inside a list, loop, conditional, subshell or function,
/// <c>read</c>, <c>mapfile</c>/<c>readarray</c>, <c>getopts</c>, <c>printf -v</c>, <c>let</c>,
/// arithmetic, <c>${name:=…}</c>, <c>unset</c>, <c>export -n</c>, a <c>for</c> variable, arrays and
/// declarations with other attributes. <c>eval</c>, <c>source</c>/<c>.</c> or a nameref anywhere
/// disables propagation for the whole text. Values may themselves be partially known
/// (<c>dir="$(pwd)"</c>, <c>tool="$dir/bin/x"</c>): unknown parts stay unknown.
/// </remarks>
internal sealed class ShellBindings
{
    private const int MaxResolutionDepth = 8;
    private static readonly HashSet<string> ArithmeticKinds = new(StringComparer.Ordinal)
    {
        "binary_expression", "unary_expression", "postfix_expression", "ternary_expression", "parenthesized_expression"
    };

    private readonly BashSyntaxTree _tree;
    private readonly int[] _function;
    private readonly bool _disabled;
    private readonly HashSet<string> _invalid = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<(int Offset, int Value)>> _definitions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<int>> _functions = new(StringComparer.Ordinal);
    private readonly Dictionary<int, List<int>> _deferred = [];
    private readonly HashSet<int> _positionalChangers = [];

    private ShellBindings(BashSyntaxTree tree)
    {
        _tree = tree;
        _function = new int[tree.Count];
        for (var node = 0; node < tree.Count; node++)
        {
            var parent = tree.Parent(node);
            _function[node] = parent < 0 ? -1 : tree.Kind(parent) == "function_definition" ? parent : _function[parent];
        }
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
                    foreach (var child in tree.NamedChildren(node)) _invalid.Add(tree.Text(child));
                    break;
                case "for_statement":
                    if (tree.ChildByField(node, "variable") is { } variable) _invalid.Add(tree.Text(variable));
                    break;
                case "variable_name" when ArithmeticKinds.Contains(tree.Kind(tree.Parent(node))):
                    _invalid.Add(tree.Text(node));
                    break;
                case "expansion":
                    if (tree.Children(node).Any(child => tree.Field(child) == "operator" && tree.Text(child) is "=" or ":=" or "::="))
                        foreach (var child in tree.NamedChildren(node).Where(child => tree.Kind(child) == "variable_name"))
                            _invalid.Add(tree.Text(child));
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
    }

    internal static ShellBindings Build(BashSyntaxTree tree) => new(tree);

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
        if (tree.Kind(parent) == "command") return; // FOO=1 cmd: the command's environment only.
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
        if (parent == tree.Root && !appending && (value is null || tree.Kind(value.Value) != "array"))
            (_definitions.TryGetValue(name, out var list) ? list : _definitions[name] = []).Add((tree.StartByte(node), value ?? -1));
        else if (tree.Kind(parent) == "declaration_command" && tree.Parent(parent) == tree.Root && !appending
                 && (value is null || tree.Kind(value.Value) != "array"))
            return; // Recorded by Declaration once its attributes are known.
        else
            _invalid.Add(name);
    }

    private void Declaration(int node, ref bool disabled)
    {
        var tree = _tree;
        var keyword = tree.Children(node).FirstOrDefault(child => !tree.IsNamed(child));
        var attributesAllowed = true;
        foreach (var child in tree.NamedChildren(node))
        {
            if (tree.Kind(child) != "word") continue;
            var option = tree.Text(child);
            if (option.Length < 2 || option[0] is not ('-' or '+')) continue;
            if (option.AsSpan(1).Contains('n') && keyword != 0 && tree.Text(keyword) is "declare" or "typeset" or "local") disabled = true;
            if (option.AsSpan(1).IndexOfAnyExcept("rxg") >= 0) attributesAllowed = false;
        }
        var topLevel = tree.Parent(node) == tree.Root;
        foreach (var child in tree.NamedChildren(node))
        {
            if (tree.Kind(child) == "variable_name")
            {
                // A bare declaration keeps the value at the program level; local shadows it.
                if (!topLevel || !attributesAllowed) _invalid.Add(tree.Text(child));
                continue;
            }
            if (tree.Kind(child) != "variable_assignment" || tree.ChildByField(child, "name") is not { } name) continue;
            var text = tree.Text(name);
            var value = tree.ChildByField(child, "value");
            var valid = topLevel && attributesAllowed && tree.Kind(name) == "variable_name"
                && (value is null || tree.Kind(value.Value) != "array")
                && !tree.Children(child).Any(token => !tree.IsNamed(token) && tree.Text(token) == "+=");
            if (valid) (_definitions.TryGetValue(text, out var list) ? list : _definitions[text] = []).Add((tree.StartByte(child), value ?? -1));
            else _invalid.Add(text);
        }
    }

    private void Command(int node, ref bool disabled)
    {
        var tree = _tree;
        var nameNode = tree.ChildByField(node, "name");
        if (nameNode is null) return;
        var name = tree.Text(nameNode.Value);
        var arguments = tree.Children(node).Where(child => tree.Field(child) == "argument").Select(tree.Text).ToArray();
        // `command`, `builtin` and `time` run the builtin they name in this shell, with its effects on variables.
        // Their own options are skipped; `command -v eval` only looks a name up, and disabling for it is conservative.
        while (name is "command" or "builtin" or "time")
        {
            var skipped = arguments.TakeWhile(argument => argument.Length > 1 && argument[0] == '-').Count();
            if (skipped >= arguments.Length) break;
            name = arguments[skipped];
            arguments = arguments[(skipped + 1)..];
        }
        switch (name)
        {
            case "eval" or "source" or ".":
                disabled = true;
                break;
            case "read" or "mapfile" or "readarray" or "getopts" or "let" or "unset" or "wait" or "export":
                foreach (var argument in arguments)
                {
                    var identifier = argument.Split('=', 2)[0];
                    if (identifier.Length > 0 && (char.IsAsciiLetter(identifier[0]) || identifier[0] == '_')
                        && identifier.All(character => char.IsAsciiLetterOrDigit(character) || character == '_'))
                        _invalid.Add(identifier);
                }
                break;
            case "printf":
                for (var index = 0; index + 1 < arguments.Length; index++)
                    if (arguments[index] == "-v") _invalid.Add(arguments[index + 1]);
                break;
            case "shift":
                _positionalChangers.Add(_function[node]);
                break;
            case "set":
                {
                    // set -euo pipefail only sets options; any other operand (or --) replaces $@.
                    for (var index = 0; index < arguments.Length; index++)
                    {
                        var argument = arguments[index];
                        if (argument.Length > 1 && argument[0] is '-' or '+' && argument != "--")
                        {
                            if (argument.AsSpan(1).Contains('o')) index++;
                            continue;
                        }
                        _positionalChangers.Add(_function[node]);
                        break;
                    }
                    break;
                }
        }
        if (_function[node] >= 0 && UsesPositional(node))
            (_deferred.TryGetValue(_function[node], out var list) ? list : _deferred[_function[node]] = []).Add(node);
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
        if (_disabled || depth >= MaxResolutionDepth || _invalid.Contains(name)
            || !_definitions.TryGetValue(name, out var definitions)) return null;
        var function = _function[use];
        (int Offset, int Value) definition;
        if (function < 0)
        {
            var offset = _tree.StartByte(use);
            var preceding = definitions.Where(item => item.Offset < offset).ToArray();
            if (preceding.Length == 0) return null;
            definition = preceding[^1];
        }
        else
        {
            // A function may run whenever it is called: only one agreed value, assigned before it is defined.
            var values = definitions.Select(item => item.Value < 0 ? "" : _tree.Text(item.Value)).Distinct(StringComparer.Ordinal).Count();
            if (values != 1 || _tree.StartByte(function) < definitions[0].Offset) return null;
            definition = definitions[0];
        }
        if (definition.Value < 0) return ShellWord.FromLiteral("");
        return BashCommandAnalyzer.EvaluateWord(_tree, definition.Value,
            new ShellWordResolver(this, null, -2, depth + 1, ResolveVariables: true));
    }

    /// <summary>Whether IFS may differ from its default anywhere in this text.</summary>
    internal bool FieldSeparatorChanged => _invalid.Contains("IFS") || _definitions.ContainsKey("IFS") || _disabled;
}

/// <summary>How words are evaluated: optional constant propagation and positional parameters.</summary>
/// <param name="Positional">The bound positional parameters, or null when unknown.</param>
/// <param name="PositionalOwner">The function whose parameters they are (-1: the program; -2: never applies).</param>
internal sealed record ShellWordResolver(ShellBindings Bindings, IReadOnlyList<ShellWord>? Positional, int PositionalOwner,
    int Depth = 0, bool ResolveVariables = false)
{
    internal ShellWord? Variable(string name, int use) => ResolveVariables ? Bindings.Resolve(name, use, Depth) : null;

    internal IReadOnlyList<ShellWord>? PositionalAt(int use) =>
        Positional is not null && Bindings.FunctionOf(use) == PositionalOwner ? Positional : null;
}
