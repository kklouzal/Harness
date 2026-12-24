using System.Text;

/// <summary>One part of a shell word after quote removal.</summary>
/// <remarks>
/// Literal parts carry their text and whether it was quoted (unquoted glob characters
/// can expand to file names; quoted ones cannot). Dynamic parts are run-time values —
/// parameter, command, arithmetic or process substitution — whose text is unknown.
/// </remarks>
internal readonly record struct ShellWordPart(string Text, bool Quoted, bool Dynamic)
{
    /// <summary>An unquoted variable whose value has blanks: the shell splits the word there.</summary>
    internal static readonly ShellWordPart Split = new(" ", false, true);
}

/// <summary>One character of a word after quote removal, or a run-time value.</summary>
internal readonly record struct ShellWordCharacter(char Value, bool Quoted, bool Dynamic)
{
    internal bool Is(char value) => Value == value && !Quoted && !Dynamic;
}

internal enum WordElementKind
{
    Char,
    /// <summary>An unknown run-time value (expansion or substitution).</summary>
    Hole,
    /// <summary>An unquoted <c>*</c>: any characters except <c>/</c>.</summary>
    GlobAny,
    /// <summary>An unquoted <c>?</c> or bracket expression: one character except <c>/</c>.</summary>
    GlobOne,
}

/// <param name="ComponentStart">For globs: the glob begins a path component, so it cannot produce a leading <c>.</c>.</param>
internal readonly record struct WordElement(WordElementKind Kind, char Char = '\0', bool ComponentStart = false);

/// <summary>A shell word with quoting removed; globs are not expanded, brace lists only by <see cref="ExpandBraces"/>.</summary>
internal sealed partial class ShellWord
{
    internal ShellWord(IReadOnlyList<ShellWordPart> parts, string source, bool unknownWordCount = false)
    {
        Parts = parts;
        Source = source;
        UnknownWordCount = unknownWordCount || parts.Any(part => part == ShellWordPart.Split);
    }

    internal static ShellWord FromLiteral(string text) => new([new(text, true, false)], text);
    internal static readonly ShellWord RuntimeArgument = new([new("", false, true)], "{}");

    /// <summary>This word with each <paramref name="token"/> replaced by input known only at run time.</summary>
    internal ShellWord WithInput(System.Text.RegularExpressions.Regex token)
    {
        if (Literal is { Length: > 0 } whole && token.Match(whole) is { Success: true, Index: 0 } match && match.Length == whole.Length) return RuntimeArgument;
        var parts = new List<ShellWordPart>();
        // A literal word is read whole: the grammar splits {}.bak into several parts.
        IReadOnlyList<ShellWordPart> source = Literal is { } literal ? [new(literal, true, false)] : Parts;
        foreach (var part in source)
        {
            var pieces = part.Dynamic ? [part.Text] : token.Split(part.Text);
            for (var index = 0; index < pieces.Length; index++)
            {
                if (index > 0) parts.Add(new("", true, true));
                parts.Add(part with { Text = pieces[index] });
            }
        }
        return parts.Count == source.Count ? this : new(parts, Source) { CodeWithInput = Literal is { } text ? token.Replace(text, "\"$$@\"") : null };
    }

    internal IReadOnlyList<ShellWordPart> Parts { get; }
    /// <summary>The word as written, for diagnostics.</summary>
    internal string Source { get; }
    /// <summary>An unbound <c>"$@"</c>, any number of words, including none; or a word that the blanks of a variable's value split.</summary>
    internal bool UnknownWordCount { get; }
    /// <summary>
    /// The words this argument becomes with statically known variables substituted
    /// (<see cref="ShellBindings"/>), when that differs; used where the word names code to run.
    /// </summary>
    internal IReadOnlyList<ShellWord>? Resolved { get; init; }
    /// <summary>
    /// For a word <c>xargs -I</c>, <c>find -exec</c> or <c>parallel</c> writes its input into: the word as shell
    /// code with <c>"$@"</c> in the input's place, analysed when the word is a command string (<c>sh -c '… {}'</c>).
    /// </summary>
    internal string? CodeWithInput { get; init; }
    internal bool IsLiteral => Parts.All(part => !part.Dynamic);
    internal bool IsFullyDynamic => Parts.Count > 0 && Parts.All(part => part.Dynamic || part.Text.Length == 0)
        && Parts.Any(part => part.Dynamic);
    /// <summary>The value when <see cref="IsLiteral"/>; null otherwise.</summary>
    internal string? Literal => IsLiteral ? string.Concat(Parts.Select(part => part.Text)) : null;
    /// <summary>The word starts with a <c>~</c> that is quoted where it is written: a file of that name, not the home directory.</summary>
    internal bool HasQuotedTilde => Source is ['\'' or '"' or '\\', ..] && !Source.Contains('$') && Literal?.StartsWith('~') == true;
    /// <summary><see cref="Literal"/> as a path in which a leading <c>~</c> is the home directory.</summary>
    internal string? PathLiteral => HasQuotedTilde ? "./" + Literal : Literal;

    internal bool HasUnquotedGlob => Parts.Any(part => !part.Dynamic && !part.Quoted
        && part.Text.AsSpan().IndexOfAny("*?[") >= 0);

    /// <summary>
    /// An unquoted glob or brace in the word: bash expands these (pathname expansion, brace lists)
    /// before running the command, so a command-name word spelled this way may run a different program.
    /// </summary>
    internal bool HasUnquotedGlobOrBrace => Parts.Any(part => !part.Dynamic && !part.Quoted
        && part.Text.AsSpan().IndexOfAny("*?[{}") >= 0);

    /// <summary>Elements for command patterns: quoting removed, globs literal, values as holes.</summary>
    internal WordElement[] CommandElements()
    {
        var elements = new List<WordElement>();
        foreach (var part in Parts)
        {
            if (part.Dynamic) elements.Add(new(WordElementKind.Hole));
            else foreach (var character in part.Text) elements.Add(new(WordElementKind.Char, character));
        }
        return elements.ToArray();
    }

    private List<ShellWordCharacter> Characters()
    {
        var characters = new List<ShellWordCharacter>();
        foreach (var part in Parts)
        {
            if (part.Dynamic) characters.Add(new('\0', part.Quoted, true));
            else foreach (var character in part.Text) characters.Add(new(character, part.Quoted, false));
        }
        return characters;
    }

    /// <summary>Elements for path rules: unquoted glob characters become glob elements.</summary>
    internal WordElement[] PathElements()
    {
        var characters = Characters();
        var elements = new List<WordElement>(characters.Count);
        for (var index = 0; index < characters.Count; index++)
        {
            var character = characters[index];
            var componentStart = elements.Count == 0
                || elements[^1] is { Kind: WordElementKind.Char, Char: '/' };
            if (character.Dynamic) elements.Add(new(WordElementKind.Hole));
            else if (character.Is('*')) elements.Add(new(WordElementKind.GlobAny, ComponentStart: componentStart));
            else if (character.Is('?')) elements.Add(new(WordElementKind.GlobOne, ComponentStart: componentStart));
            else if (character.Is('[') && BracketExpression(characters, index) is var (end, computed))
            {
                elements.Add(computed ? new(WordElementKind.Hole) : new(WordElementKind.GlobOne, ComponentStart: componentStart));
                index = end;
            }
            else elements.Add(new(WordElementKind.Char, character.Value));
        }
        return elements.ToArray();
    }

    /// <summary>The word with every path component that holds a glob, or a leading <c>~</c>, as a run-time value.</summary>
    internal ShellWord WithRunTime(bool globs, bool home)
    {
        if (!globs && !home) return this;
        var characters = Characters();
        var changed = new List<ShellWordCharacter>(characters.Count);
        for (var start = 0; start <= characters.Count;)
        {
            var end = characters.FindIndex(start, character => character is { Dynamic: false, Value: '/' });
            if (end < 0) end = characters.Count;
            var component = characters.GetRange(start, end - start);
            if (home && start == 0 && component.Count > 0 && component[0].Is('~')
                || globs && component.Any(character => character.Is('*') || character.Is('?') || character.Is('[')))
                changed.Add(new('\0', false, true));
            else changed.AddRange(component);
            if (end < characters.Count) changed.Add(characters[end]);
            start = end + 1;
        }
        return changed.SequenceEqual(characters) ? this : FromCharacters(changed);
    }

    private const int MaxBracketLength = 128;
    private const int MaxBracketClassLength = 24;

    /// <summary>
    /// The bracket expression an unquoted <c>[</c> starts, or null when the <c>[</c> is literal: a first <c>]</c> is a
    /// member, <c>[:lower:]</c>, <c>[.x.]</c> and <c>[=x=]</c> hold a <c>]</c> of their own, quoted characters are members,
    /// and a <c>/</c> ends the attempt. A run-time value in it can close it early, so it can then be any text; so can one
    /// too long to read.
    /// </summary>
    private static (int End, bool Computed)? BracketExpression(List<ShellWordCharacter> characters, int start)
    {
        var computed = false;
        var first = start + 1;
        if (first < characters.Count && (characters[first].Is('!') || characters[first].Is('^'))) first++;
        for (var index = first; index < characters.Count; index++)
        {
            var character = characters[index];
            if (index - start > MaxBracketLength) return (characters.Count - 1, true);
            if (character.Dynamic) computed = true;
            else if (character.Value == '/') return computed ? (index - 1, true) : null;
            else if (character.Is(']') && index > first) return (index, computed);
            else if (character.Is('[') && index + 1 < characters.Count && characters[index + 1] is { Quoted: false, Value: ':' or '.' or '=' } kind)
            {
                for (var close = index + 2; close + 1 < characters.Count && close - index < MaxBracketClassLength; close++)
                    if (characters[close].Is(kind.Value) && characters[close + 1].Is(']'))
                    {
                        index = close + 1;
                        break;
                    }
            }
        }
        return computed ? (characters.Count - 1, true) : null;
    }

    /// <summary>
    /// The words Bash's brace expansion makes of this one: one for each alternative of a <c>{a,b}</c> list, nested and
    /// repeated lists included. A range (<c>{a..z}</c>) is a run-time value. Null when they hold more characters than
    /// <paramref name="budget"/> has left.
    /// </summary>
    internal IReadOnlyList<ShellWord>? ExpandBraces(ref int budget)
    {
        if (!Parts.Any(part => !part.Dynamic && !part.Quoted && part.Text.Contains('{'))) return [this];
        var pending = new Stack<List<ShellWordCharacter>>();
        pending.Push(Characters());
        budget -= pending.Peek().Count;
        if (budget < 0) return null;
        if (FirstBraceList(pending.Peek()) is null) return [this];
        var words = new List<ShellWord>();
        while (pending.TryPop(out var word))
        {
            if (FirstBraceList(word) is not { } list)
            {
                // {$,a}x makes $x and ax: what follows a $ that braces moved is only known at run time.
                if (word.FindIndex(character => character.Is('$')) is >= 0 and var dollar) word = [.. word[..dollar], new('\0', false, true)];
                if (word.Count == 0) continue; // Bash drops an empty one.
                words.Add(FromCharacters(word));
                // A word with a run-time part keeps the whole text it was written in for display.
                if (!words[^1].IsLiteral && (budget -= Source.Length) < 0) return null;
                continue;
            }
            List<ShellWordCharacter>[] alternatives = list.Commas.Count == 0
                ? [[new('\0', false, true)]]
                : [.. list.Commas.Prepend(list.Open).Zip(list.Commas.Append(list.Close), (from, to) => word.GetRange(from + 1, to - from - 1))];
            foreach (var alternative in alternatives.Reverse())
            {
                List<ShellWordCharacter> rest = [.. alternative, .. word[(list.Close + 1)..]];
                // Braces expand before variables, so $x{a,b} names $xa and $xb.
                if (list.Open > 0 && word[list.Open - 1] is { Dynamic: true, Quoted: false })
                    rest.RemoveRange(0, rest.TakeWhile(character => character is { Quoted: false, Dynamic: false }
                        && (char.IsAsciiLetterOrDigit(character.Value) || character.Value == '_')).Count());
                List<ShellWordCharacter> expanded = [.. word[..list.Open], .. rest];
                budget -= expanded.Count + 1;
                if (budget < 0) return null;
                pending.Push(expanded);
            }
        }
        return words;
    }

    /// <summary>The first brace group that expands: one with a comma of its own, or a range.</summary>
    private static (int Open, int Close, List<int> Commas)? FirstBraceList(List<ShellWordCharacter> word)
    {
        var open = new Stack<(int Index, List<int> Commas)>();
        (int Open, int Close, List<int> Commas)? first = null;
        for (var index = 0; index < word.Count; index++)
        {
            if (word[index].Is('{')) open.Push((index, []));
            else if (word[index].Is(',') && open.TryPeek(out var list)) list.Commas.Add(index);
            else if (word[index].Is('}') && open.TryPop(out var closed) && !(first?.Open < closed.Index)
                     && (closed.Commas.Count > 0 || IsRange(word, closed.Index + 1, index)))
                first = (closed.Index, index, closed.Commas);
        }
        return first;
    }

    private static bool IsRange(List<ShellWordCharacter> word, int start, int end) =>
        end - start is >= 4 and <= 64 && word.GetRange(start, end - start) is var range
        && range.All(character => !character.Quoted && !character.Dynamic)
        && BraceRange().IsMatch(string.Concat(range.Select(character => character.Value)));

    [System.Text.RegularExpressions.GeneratedRegex(@"^(?:[A-Za-z]\.\.[A-Za-z]|[+-]?[0-9]+\.\.[+-]?[0-9]+)(?:\.\.[+-]?[0-9]+)?\z", System.Text.RegularExpressions.RegexOptions.CultureInvariant)]
    private static partial System.Text.RegularExpressions.Regex BraceRange();

    private ShellWord FromCharacters(List<ShellWordCharacter> characters)
    {
        var parts = new List<ShellWordPart>();
        for (var start = 0; start < characters.Count;)
        {
            var (_, quoted, dynamic) = characters[start];
            var end = start + 1;
            while (!dynamic && end < characters.Count && !characters[end].Dynamic && characters[end].Quoted == quoted) end++;
            parts.Add(new(dynamic ? "" : string.Concat(characters.GetRange(start, end - start).Select(character => character.Value)), quoted, dynamic));
            start = end;
        }
        var literal = characters.All(character => !character.Dynamic);
        return new(parts, literal ? string.Concat(parts.Select(part => part.Text)) : Source);
    }

    public override string ToString() => Source;
}

internal sealed record ShellCommandInvocation(IReadOnlyList<ShellWord> Argv, string Source, string Origin)
{
    internal string Display => string.Join(' ', Argv.Select(word => word.Source));
}

internal sealed record ShellPathAccess(ShellWord Path, PathAccess Access, string Construct, string Origin);

/// <summary>Execution whose commands cannot be known before it runs.</summary>
internal sealed record ShellOpaqueConstruct(string Construct, string Source, string Suggestion, string Origin);

/// <summary>
/// An assignment to <c>BASH_ALIASES</c>, which defines aliases: <see cref="Name"/> is the element's key
/// (<c>BASH_ALIASES[x]=rm</c> defines alias x) and null for a whole-array assignment; <see cref="Value"/> is null for an
/// array value; <see cref="Append"/> marks <c>+=</c>, which adds to the alias's earlier text.
/// </summary>
internal sealed record ShellAliasAssignment(ShellWord? Name, ShellWord? Value, bool Append, string Source);

/// <param name="GlobsChanged">A shell option or variable changes what globs match (dotglob, globstar, …).</param>
/// <param name="HomeAssigned">HOME is assigned, so <c>~</c> may be any directory.</param>
internal sealed record BashAnalysis(
    IReadOnlyList<ShellCommandInvocation> Commands,
    IReadOnlyList<ShellPathAccess> Paths,
    IReadOnlyList<ShellOpaqueConstruct> Opaque,
    IReadOnlyList<ShellAliasAssignment> AliasAssignments,
    bool GlobsChanged,
    bool HomeAssigned);

internal enum ShellScriptReadStatus
{
    Found,
    NotFound,
    TooLarge,
    Unreadable,
    /// <summary>A symbolic link leads outside the root; <see cref="ShellScriptRead.Target"/> is its absolute target.</summary>
    OutsideRoot,
}

internal sealed record ShellScriptRead(ShellScriptReadStatus Status, byte[]? Content = null, string? Error = null, string? Target = null);

/// <summary>Reads workspace files named by shell commands (scripts run by path or sourced).</summary>
internal interface IShellScriptReader
{
    /// <param name="relativePath">A normalized workspace-relative path.</param>
    ShellScriptRead Read(string relativePath, int maximumBytes);
}

/// <summary>
/// Reads scripts with the same openat2 confinement as the file tools. A symbolic link as the
/// final path component (for example node_modules/.bin entries) is followed lexically within
/// the root, at most <see cref="MaxLinks"/> times; a link that leaves the root is reported
/// with its target. Links in parent directories are refused.
/// </summary>
internal sealed class WorkspaceShellScriptReader(string workspace, ShellPathRoot? root = null) : IShellScriptReader
{
    private readonly ShellPathRoot _root = root ?? new(WorkspacePathNormalization.ExecVisibleRoot(workspace),
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspace)));

    internal const int MaxLinks = 8;

    public ShellScriptRead Read(string relativePath, int maximumBytes)
    {
        var path = relativePath;
        for (var link = 0; link <= MaxLinks; link++)
        {
            try
            {
                using var parent = WorkspaceFileSystem.OpenParent(workspace, path, createParents: false);
                if (parent.ReadSymbolicLink(parent.FileName) is { } target)
                {
                    var directory = path.Contains('/') ? path[..path.LastIndexOf('/')] : "";
                    string? next;
                    if (target.StartsWith('/'))
                    {
                        next = BashCommandAnalyzer.WorkspaceRelative(target, _root);
                        if (next is null) return new(ShellScriptReadStatus.OutsideRoot, Target: target);
                    }
                    else next = directory.Length == 0 ? target : directory + "/" + target;
                    next = BashCommandAnalyzer.NormalizeRelative(next);
                    if (next is null or ".") return new(ShellScriptReadStatus.Unreadable, Error: "the symbolic link leaves the workspace");
                    path = next;
                    continue;
                }
                using var stream = parent.OpenFileForRead();
                var buffer = new byte[maximumBytes + 1];
                var total = 0;
                int read;
                while (total < buffer.Length && (read = stream.Read(buffer, total, buffer.Length - total)) > 0)
                    total += read;
                // A file over the bound still reports its first bytes: the caller decides from
                // them whether it is shell text at all (a large binary is never analysed).
                return total > maximumBytes
                    ? new(ShellScriptReadStatus.TooLarge, buffer[..maximumBytes])
                    : new(ShellScriptReadStatus.Found, buffer[..total]);
            }
            catch (IOException exception) when (WorkspaceFileSystem.IsMissingPath(exception))
            {
                return new(ShellScriptReadStatus.NotFound);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                return new(ShellScriptReadStatus.Unreadable, Error: TextBounds.BoundDiagnostic(exception.Message, 200));
            }
        }
        return new(ShellScriptReadStatus.Unreadable, Error: $"more than {MaxLinks} symbolic links");
    }
}

/// <summary>Where shell paths are resolved: the execution root as the command sees it.</summary>
/// <param name="ExecVisibleRoot">The root's absolute path inside exec (its initial working directory).</param>
/// <param name="ServerRoot">The same directory as the server sees it, when known.</param>
internal sealed record ShellPathRoot(string ExecVisibleRoot, string? ServerRoot);

/// <summary>
/// Extracts every simple command a Bash command line would run, the files its redirects
/// and well-known file commands read or write, and the constructs whose commands are only
/// known at run time. It never runs anything. See docs/execution.md "Deny rules".
/// </summary>
internal sealed partial class BashCommandAnalyzer
{
    internal const int MaxDepth = 4;
    internal const int MaxScriptBytes = 256 * 1024;
    internal const int MaxScripts = 16;
    internal const int MaxTotalBytes = 1024 * 1024;
    internal const int MaxCommands = 4096;
    internal const int MaxBraceCharacters = 128 * 1024;

    private static readonly HashSet<string> Shells = new(StringComparer.Ordinal) { "bash", "sh", "dash", "zsh", "ksh", "ash", "mksh", "rbash" };
    private static readonly HashSet<string> WritableTemporaryRoots = new(StringComparer.Ordinal) { "/tmp", "/dev/shm", "/var/tmp", "/run" };

    private readonly IBashParser? _parser;
    private readonly string? _parserDiagnostic;
    private readonly IShellScriptReader? _scripts;
    private readonly ShellPathRoot? _root;
    private readonly bool _expandBraces;

    /// <param name="expandBraces">Whether an argument's brace list becomes the words bash makes of it; false for a caller that expands them itself.</param>
    internal BashCommandAnalyzer(IBashParser? parser, string? parserDiagnostic, IShellScriptReader? scripts, ShellPathRoot? root,
        bool expandBraces = true)
    {
        _expandBraces = expandBraces;
        _parser = parser;
        _parserDiagnostic = parserDiagnostic;
        _scripts = scripts;
        _root = root;
    }

    internal BashAnalysis Analyze(string command)
    {
        var state = new State();
        if (_parser is null)
        {
            state.Opaque.Add(new("parser unavailable",
                TextBounds.BoundDiagnostic(command, 200),
                "The shell parser is unavailable (" + (_parserDiagnostic ?? "not loaded")
                + "). Commands cannot be checked against shell or path rules, so they are refused until the server's parser library is restored or those rules are disabled in Settings → Rules.",
                "command"));
            return state.ToAnalysis();
        }
        AnalyzeSource(Encoding.UTF8.GetBytes(command), "command", 0, state);
        if (state.Budget.Exhausted)
            state.Opaque.Add(new("analysis size limit", "command",
                "This text repeats too much of itself through its variables, function calls or nested substitutions to be analysed. Write it with less repetition, or split it.",
                "command"));
        foreach (var (path, exists, construct) in state.ProgramFiles)
            if (state.Paths.Where(access => exists ? ReplacesContent(access) : (access.Access & PathAccess.Write) != 0)
                    .Select(access => access.Path.PathLiteral).Concat(state.PlacedFiles)
                    .Any(written => written is not null && ResolveScriptPath(written, out _) == path))
                state.Opaque.Add(construct);
        // Alias expansion (shopt -s expand_aliases) rewrites a command's first word at run time, so
        // an aliased command's real program cannot be read. The pair is rare outside interactive use.
        if (state.ExpandAliases)
            foreach (var (aliasSource, origin) in state.AliasDefinitions)
                state.Opaque.Add(new("alias expansion enabled", aliasSource,
                    "This text turns on alias expansion and defines an alias, so a later command's real program cannot be determined. Call commands by their real names instead of defining and using aliases.",
                    origin));
        if (state is { HomeAssigned: true, HomeScript: { } homeScript })
            state.Opaque.Add(new("script in an assigned home directory", homeScript.Source,
                "This text sets HOME and runs a script or shell startup file from ~, so which file runs cannot be determined. Run the script by its path from the workspace root, or leave HOME unchanged.",
                homeScript.Origin));
        return state.ToAnalysis();
    }

    /// <summary>Whether an access gives an existing file new content; chmod, touch, rm and moving it away do not.</summary>
    private static bool ReplacesContent(ShellPathAccess access) => access.Construct == "sed" ? (access.Access & PathAccess.Write) != 0
        : access.Access == PathAccess.Write && (access.Construct is "tee" or "cp" or "ln" or "install" or "mv" or "dd of="
            || access.Construct.StartsWith("redirect", StringComparison.Ordinal)
            || access.Construct.StartsWith("curl", StringComparison.Ordinal) || access.Construct.StartsWith("wget", StringComparison.Ordinal));

    private sealed class State
    {
        internal readonly List<ShellCommandInvocation> Commands = [];
        internal readonly List<ShellPathAccess> Paths = [];
        internal readonly List<ShellOpaqueConstruct> Opaque = [];
        /// <summary>Scripts already analysed: the calls seen of one that uses its parameters, otherwise null.</summary>
        internal readonly Dictionary<string, HashSet<string>?> ScriptsSeen = new(StringComparer.Ordinal);
        internal readonly HashSet<string> ActiveScripts = new(StringComparer.Ordinal);
        internal readonly HashSet<string> MissingScripts = new(StringComparer.Ordinal);
        /// <summary>
        /// Files run by path that did not exist yet, or were read here before the command ran: opaque only if this
        /// command writes them, since what runs is then not what was inspected.
        /// </summary>
        internal readonly List<(string Path, bool Exists, ShellOpaqueConstruct Construct)> ProgramFiles = [];
        /// <summary>Files a command names only by their directory: cp a.sh bin/ writes bin/a.sh, curl -O URL its last segment.</summary>
        internal readonly List<string> PlacedFiles = [];
        /// <summary>Alias definitions; opaque only when <see cref="ExpandAliases"/> also appears.</summary>
        internal readonly List<(string Source, string Origin)> AliasDefinitions = [];
        internal readonly List<ShellAliasAssignment> AliasAssignments = [];
        internal bool ExpandAliases;
        internal bool GlobsChanged;
        internal bool HomeAssigned;
        /// <summary>A script or shell startup file run from <c>~</c>; opaque only when <see cref="HomeAssigned"/> is also set.</summary>
        internal (string Source, string Origin)? HomeScript;
        /// <summary>Root-relative directories cd/pushd may have changed to, in text order.</summary>
        internal readonly List<string> DirectoryChanges = [];
        /// <summary>A cd/pushd/popd whose target is only known at run time.</summary>
        internal bool ComputedDirectoryChange;
        internal int TotalBytes;
        internal readonly AnalysisBudget Budget = new(8 * MaxTotalBytes);
        internal int Scripts;
        internal bool CommandLimitReported;
        /// <summary>Characters brace expansion may still produce; negative once it needed more.</summary>
        internal int BraceBudget = MaxBraceCharacters;

        internal BashAnalysis ToAnalysis() => new(Commands.ToArray(), Paths.ToArray(), Opaque.ToArray(), AliasAssignments.ToArray(), GlobsChanged, HomeAssigned);
    }

    private const int MaxWrappers = 8;
    internal const int MaxInlineDepth = 4;
    internal const int MaxPositionalWords = 64;

    /// <param name="Depth">Nesting of analysed code (bash -c, eval, scripts, here-documents).</param>
    /// <param name="Wrappers">Command wrappers (env, sudo, xargs, ...) unwrapped for the current command.</param>
    /// <param name="Positional">Bound positional parameters of <paramref name="PositionalOwner"/>, or null when unknown.</param>
    /// <param name="PositionalOwner">The function whose parameters are bound (-1: the script or command line).</param>
    /// <param name="Inlined">Function definitions already analysed for a call in this text.</param>
    /// <param name="Command">The syntax node of the command being examined.</param>
    /// <param name="RuntimeInput">This text's own standard input is known only at run time (<c>… | bash -c '…'</c>).</param>
    /// <param name="Loops">The words that the loops around the command being examined give their variables.</param>
    private sealed record Scope(BashSyntaxTree Tree, string Origin, int Depth, State State, ShellBindings Bindings,
        HashSet<int> Inlined, int Wrappers = 0, IReadOnlyList<ShellWord>? Positional = null, int PositionalOwner = -1,
        int InlineDepth = 0, int Command = 0, bool RuntimeInput = false, IReadOnlyDictionary<int, ShellWord>? Loops = null)
    {
        internal ShellWordResolver Resolver(bool variables = false) =>
            new(Bindings, Positional, PositionalOwner, ResolveVariables: variables, Loops: Loops);
    }

    private void AnalyzeSource(byte[] source, string origin, int depth, State state, IReadOnlyList<ShellWord>? positional = null,
        bool runtimeInput = false)
    {
        state.TotalBytes += source.Length;
        if (state.TotalBytes > MaxTotalBytes)
        {
            state.Opaque.Add(new("analysis size limit", origin,
                $"The command and the scripts it runs exceed the {MaxTotalBytes / 1024} KiB analysis limit. Split the work into smaller scripts or commands.", origin));
            return;
        }
        source = SeparateLines(source);
        var outcome = _parser!.Parse(source);
        if (outcome.Status != BashParseStatus.Ok || outcome.Tree is null)
        {
            state.Opaque.Add(new("unparsed shell text", origin, outcome.Status switch
            {
                BashParseStatus.TimedOut => "Parsing exceeded its time limit. Split the command into smaller commands or scripts.",
                BashParseStatus.NodeLimit or BashParseStatus.SourceTooLarge => "The shell text is too large to analyse. Split it into smaller commands or scripts.",
                _ => "The shell parser failed on this text. Simplify the command."
            }, origin));
            return;
        }
        var tree = outcome.Tree;
        if (tree.HasSyntaxError(out var errorNode))
        {
            var offset = tree.StartByte(errorNode);
            var near = TextBounds.BoundDiagnostic(Encoding.UTF8.GetString(source, offset,
                Math.Min(40, source.Length - offset)), 60);
            state.Opaque.Add(new("syntax error", origin,
                $"Bash cannot parse this text near byte {offset} ('{near}'). Fix the syntax; unbalanced quotes, parentheses or here-documents and the unsupported '<>' redirect are common causes.",
                origin));
            return;
        }
        var bindings = ShellBindings.Build(tree, state.Budget);
        var scope = new Scope(tree, origin, depth, state, bindings, [],
            Positional: positional is null || bindings.ChangesPositional(-1) ? null : positional, RuntimeInput: runtimeInput);
        // Past either limit the text is refused, whatever the rest of it does.
        for (var node = 0; node < tree.Count && !state.Budget.Exhausted && !state.CommandLimitReported; node++)
        {
            switch (tree.Kind(node))
            {
                case "declaration_command" or "unset_command" or "file_redirect" or "variable_assignment" or "expansion"
                    when !state.Budget.Spend(tree.EndByte(node) - tree.StartByte(node)):
                    break;
                // Commands of a function that use its parameters are analysed per call (Inline).
                case "command" when !bindings.IsDeferred(node):
                    ProcessCommand(scope, node);
                    break;
                case "declaration_command" or "unset_command":
                    ProcessDeclaration(scope, node);
                    break;
                case "file_redirect":
                    ProcessRedirect(scope, node);
                    break;
                case "heredoc_redirect":
                    ProcessHereDocument(scope, node);
                    break;
                case "redirected_statement" when HidesCommand(tree, node):
                    Opaque(scope, "command after a redirect", tree.Text(node),
                        "The command's name follows a redirect in a place where it cannot be read. Write the redirect after the command.");
                    break;
                // The grammar leaves backquotes in ${x:-`…`} unread.
                case "expansion" when tree.NamedChildren(node).SelectMany(child => tree.NamedChildren(child).Prepend(child))
                        .Any(child => tree.Kind(child) is "word" or "regex" && tree.Text(child).Contains('`')):
                    AnalyzeBackquoted(scope, tree.Text(node));
                    break;
                case "variable_assignment":
                    CheckStartupVariable(scope, tree.ChildByField(node, "name") is { } assigned ? tree.Text(assigned) : null,
                        tree.Text(node), tree.ChildByField(node, "value") is { } assignedValue
                            ? EvaluateWord(tree, assignedValue) : ShellWord.FromLiteral(""));
                    CheckAliasAssignment(scope, node);
                    break;
            }
        }
        // Functions never called here may still run (traps, other scripts): analyse with unknown parameters.
        foreach (var function in bindings.AllFunctions.Where(function => !scope.Inlined.Contains(function)).ToArray())
            foreach (var command in bindings.DeferredCommands(function))
                ProcessCommand(scope with { Positional = null, PositionalOwner = function }, command);
    }

    /// <summary>
    /// Changes the blanks at line starts that tree-sitter-bash 0.25.1 misreads. It takes a line that starts with a backslash
    /// (<c>\rm x</c>) for a part of the line before it; with a blank in front it is read as the command it is. In a
    /// here-document it takes <c>$(…)</c> after leading blanks for text; without them it is read. A line that continues the one
    /// before stays as it is, unless a blank already ends the word there: that backslash can also be the end of a comment.
    /// </summary>
    private static byte[] SeparateLines(byte[] source)
    {
        var separated = new List<byte>(source.Length + 16);
        for (var index = 0; index < source.Length; index++)
        {
            var continues = source[index] == '\\' && index + 1 < source.Length;
            if (continues) separated.Add(source[index++]);
            separated.Add(source[index]);
            if (source[index] != '\n' || continues && !(index > 1 && source[index - 2] is (byte)' ' or (byte)'\t')) continue;
            var line = source.AsSpan(index + 1);
            if (line.StartsWith("\\"u8)) separated.Add((byte)' ');
            else if (line.TrimStart(" \t\r\v\f"u8).StartsWith("$("u8)) index += line.Length - line.TrimStart(" \t\r\v\f"u8).Length;
        }
        return [.. separated];
    }

    // BASH_ALIASES holds the shell's aliases: assigning to it (BASH_ALIASES[x]=rm) defines an alias like `alias x=rm`.
    private static void CheckAliasAssignment(Scope scope, int node)
    {
        var tree = scope.Tree;
        if (tree.ChildByField(node, "name") is not { } name) return;
        var element = tree.Kind(name) == "subscript";
        if ((element ? tree.ChildByField(name, "name") : name) is not { } variable || tree.Text(variable) != "BASH_ALIASES") return;
        var source = TextBounds.BoundDiagnostic(tree.Text(node), 200);
        scope.State.AliasDefinitions.Add((source, scope.Origin));
        var key = element && tree.ChildByField(name, "index") is { } index ? EvaluateWord(tree, index, scope.Resolver()) : null;
        var value = tree.ChildByField(node, "value") is { } assigned && tree.Kind(assigned) != "array" ? EvaluateWord(tree, assigned, scope.Resolver()) : null;
        var append = tree.Children(node).Any(child => !tree.IsNamed(child) && tree.Text(child) == "+=");
        scope.State.AliasAssignments.Add(new(key, value, append, source));
    }

    // BASH_ENV (non-interactive bash) and ENV (sh, interactive bash) name a file the next shell
    // runs before its own commands; that file is not part of the analysed text.
    private void CheckStartupVariable(Scope scope, string? name, string source, ShellWord value)
    {
        if (name is "BASH_ENV" or "ENV")
            Opaque(scope, "shell startup file variable", source,
                $"{name} makes a later shell run a startup file before its commands, and that file cannot be inspected here. Run the file as a script (bash <file>) instead of naming it in {name}.");
        else if (name is "HOME") scope.State.HomeAssigned = true;
        else if (name is "GLOBIGNORE") scope.State.GlobsChanged = true; // Also turns dotglob on.
        else if (name is "POSIXLY_CORRECT") SetShellOption(scope.State, "posix");
        else if (name is "BASHOPTS" or "SHELLOPTS") // Options of the bash it runs.
        {
            if (value.Literal is not { } options) SetShellOption(scope.State, null);
            else foreach (var option in options.Split(':')) SetShellOption(scope.State, option);
        }
        // GIT_CONFIG_KEY_<n> and GIT_CONFIG_PARAMETERS add git configuration for the git it runs; an
        // alias.* entry makes a git subcommand name run another command (or shell code).
        else if (name is not null && (name == "GIT_CONFIG_PARAMETERS" || GitConfigKeyVariable().IsMatch(name))
                 && (value.Literal is not { } literal || literal.Contains("alias.", StringComparison.OrdinalIgnoreCase)))
            GitAliasOpaque(scope, source);
    }

    /// <summary>Records an option that changes how words are read; null for one only known at run time.</summary>
    private static void SetShellOption(State state, string? option)
    {
        if (option is null or "expand_aliases" or "posix") state.ExpandAliases = true;
        if (option is null or "dotglob" or "extglob" or "globskipdots" or "globstar" or "nocaseglob") state.GlobsChanged = true;
    }

    private void KeywordAssignments(Scope scope, string source) =>
        Opaque(scope, "assignments after a command's name", source,
            "With the option -k (keyword) the shell also takes NAME=value after a command's name as an assignment. Write assignments before the command instead.");

    [System.Text.RegularExpressions.GeneratedRegex(@"^GIT_CONFIG_KEY_[0-9]+\z", System.Text.RegularExpressions.RegexOptions.CultureInvariant)]
    private static partial System.Text.RegularExpressions.Regex GitConfigKeyVariable();

    private void GitAliasOpaque(Scope scope, string source) =>
        Opaque(scope, "git alias defined in the command", source,
            "This command defines a git alias (alias.* through -c, --config-env or GIT_CONFIG_*), so the git subcommand that runs cannot be checked against the rules. Run the real git subcommand instead of an alias.");

    // git's global options before the subcommand: -c NAME=VALUE and --config-env=NAME=ENVVAR set
    // configuration for this run, so an alias.* entry turns the subcommand into another command.
    private void InspectGitGlobalOptions(Scope scope, IReadOnlyList<ShellWord> arguments, string source)
    {
        for (var index = 0; index < arguments.Count; index++)
        {
            var literal = arguments[index].Literal;
            if (literal is null || literal == "--" || !literal.StartsWith('-')) return; // the subcommand
            ShellWord? setting = null;
            if (literal is "-c" or "--config-env")
                setting = index + 1 < arguments.Count ? arguments[++index] : null;
            else if (literal.StartsWith("--config-env=", StringComparison.Ordinal))
                setting = ShellWord.FromLiteral(literal["--config-env=".Length..]);
            else if (literal is "-C" or "--git-dir" or "--work-tree" or "--namespace" or "--super-prefix" or "--exec-path")
            {
                index++; // a separate value
                continue;
            }
            if (setting is null) continue;
            if (setting.Literal is not { } key || key.StartsWith("alias.", StringComparison.OrdinalIgnoreCase))
            {
                GitAliasOpaque(scope, source);
                return;
            }
        }
    }

    /// <summary>
    /// The substitutions of an unquoted here-document that the grammar leaves unread: all in backquotes, and the
    /// <c>$(…)</c> that <see cref="SeparateLines"/> cannot help, such as one behind <c>\\</c> at a line start.
    /// </summary>
    private void ProcessHereDocument(Scope scope, int node)
    {
        var tree = scope.Tree;
        if (tree.Children(node).FirstOrDefault(child => tree.Kind(child) == "heredoc_body") is not (> 0 and var body)
            || tree.Children(node).FirstOrDefault(child => tree.Kind(child) == "heredoc_start") is not (> 0 and var start)
            || IsQuotedDelimiter(tree, start)) return;
        var source = tree.Source;
        var unread = new List<byte>();
        var read = tree.StartByte(body);
        foreach (var child in tree.Children(body).Where(child => tree.Kind(child) != "heredoc_content").Append(-1))
        {
            var end = child < 0 ? tree.EndByte(body) : tree.StartByte(child);
            for (; read < end; read++)
            {
                if (source.AsSpan(read..end).StartsWith("$("u8))
                {
                    // At the start of a here-document it is read, with everything after it.
                    var delimiter = tree.Text(start);
                    AnalyzeBackquoted(scope, Encoding.UTF8.GetString([.. unread]));
                    AnalyzeNested(scope, $": <<{delimiter}\n{Encoding.UTF8.GetString(source.AsSpan(read..tree.EndByte(body)))}\n{delimiter}\n", "here-document");
                    return;
                }
                unread.Add(source[read]);
                if (source[read] == '\\' && read + 1 < end) unread.Add(source[++read]);
            }
            if (child >= 0) read = tree.EndByte(child);
        }
        AnalyzeBackquoted(scope, Encoding.UTF8.GetString([.. unread]));
    }

    /// <summary>The commands in the backquotes of a text that the grammar read as plain text.</summary>
    private void AnalyzeBackquoted(Scope scope, string text)
    {
        if (!text.Contains('`') || scope.State.TotalBytes > MaxTotalBytes) return; // Over the limit it is refused already.
        var code = new StringBuilder();
        var inside = false;
        for (var index = 0; index < text.Length; index++)
        {
            if (text[index] == '`')
            {
                inside = !inside;
                code.Append('\n');
            }
            else
            {
                var escaped = text[index] == '\\' && index + 1 < text.Length;
                if (escaped && (!inside || text[index + 1] is '`' or '\\' or '$')) index++;
                if (inside) code.Append(text[index]);
            }
        }
        AnalyzeNested(scope, code.ToString(), "backquoted command");
    }

    private void AnalyzeNested(Scope scope, string code, string construct)
    {
        if (scope.Depth + 1 > MaxDepth)
            Opaque(scope, "nesting limit", code, "Flatten the nested shell code into one script.");
        else
            AnalyzeSource(Encoding.UTF8.GetBytes(code), $"{construct} in {scope.Origin}", scope.Depth + 1, scope.State,
                runtimeInput: scope.RuntimeInput);
    }

    private static bool IsQuotedDelimiter(BashSyntaxTree tree, int start) => tree.Text(start).AsSpan().IndexOfAny("'\"\\") >= 0;

    private void ProcessRedirect(Scope scope, int node)
    {
        var tree = scope.Tree;
        if (JoinedWords(tree, tree.Children(node).Where(child => tree.Field(child) == "destination")) is not [var destination, ..]) return;
        string? operation = null;
        foreach (var child in tree.Children(node))
            if (!tree.IsNamed(child)) operation ??= tree.Text(child);
        var word = EvaluateWord(tree, destination, scope.Resolver());
        PathAccess access;
        switch (operation)
        {
            case "<":
                access = PathAccess.Read;
                break;
            case ">" or ">>" or ">|" or "&>" or "&>>":
                access = PathAccess.Write;
                break;
            case ">&" or "<&" or ">&-" or "<&-":
                // A file-descriptor duplicate or close; "cmd >& file" (bash) writes a file.
                if (operation != ">&" || word.Literal is { } literal && (literal == "-" || literal.All(char.IsAsciiDigit))) return;
                access = PathAccess.Write;
                break;
            default:
                return;
        }
        // More than one word is an error in bash, but {a,} is one.
        foreach (var target in ExpandBraces(scope, word))
            scope.State.Paths.Add(new(target, access, $"redirect '{operation}'", scope.Origin));
    }

    private void ProcessCommand(Scope scope, int node)
    {
        var tree = scope.Tree;
        if (CommandWords(tree, node) is not [var name, .. var arguments]) return;
        // A name that a loop over literal words gives is examined as each of them.
        foreach (var loops in scope.Bindings.LoopValues(name))
        {
            if (scope.State.CommandLimitReported
                || !scope.State.Budget.Spend(tree.EndByte(node) - tree.StartByte(node), tree.Children(node).Count())) return;
            var bound = scope with { Wrappers = 0, Command = node, Loops = loops };
            // The command name is resolved through statically known variables; arguments keep their
            // written form for rule matching and carry the resolved form for wrapped command names.
            var argv = Words(bound, name, resolveVariables: true)
                .Concat(arguments.SelectMany(word => Words(bound, word, resolveVariables: false)).SelectMany(word => ExpandBraces(bound, word)))
                .ToArray();
            if (scope.Bindings.ChangesKnown(node, argv))
                Opaque(bound, "builtin named by a parameter", tree.Text(node),
                    "This call changes a variable or parameter that names a command elsewhere in this text. Write the builtin itself instead of passing it to a function.");
            Examine(bound, argv, tree.Text(node));
        }
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"(?<!\\)[\s;&|(](?:\\\n)*(\{[A-Za-z_][A-Za-z0-9_]*\}|[0-9]+)\z", System.Text.RegularExpressions.RegexOptions.CultureInvariant)]
    private static partial System.Text.RegularExpressions.Regex DescriptorWord();

    /// <summary>
    /// The descriptor in front of a redirect that starts at <paramref name="start"/> where the grammar reads it as a word of
    /// the command: <c>{name}&gt;file</c>, and a number after a line continuation. Null when there is none, also when they
    /// only end a word (<c>a\ 2&gt;file</c>).
    /// </summary>
    private static string? DescriptorBefore(BashSyntaxTree tree, int start)
    {
        if (start >= tree.Source.Length || tree.Source[start] is not ((byte)'<' or (byte)'>')) return null;
        var from = Math.Max(0, start - 64);
        var before = Encoding.Latin1.GetString(tree.Source.AsSpan(from..start));
        return DescriptorWord().Match(from == 0 ? "\n" + before : before) is { Success: true } match ? match.Groups[1].Value : null;
    }

    /// <summary>
    /// The words of a simple command, its name first, each as the nodes that form it. Words after a redirect's target or a
    /// here-document's delimiter (<c>git &gt;log push</c>, <c>git &lt;&lt;EOF push</c>) are the command's, but the grammar
    /// puts them in the redirect.
    /// </summary>
    internal static List<int[]> CommandWords(BashSyntaxTree tree, int command)
    {
        if (tree.ChildByField(command, "name") is not { } name) return [];
        var words = JoinedWords(tree, tree.Children(command).Where(child => tree.Field(child) == "argument").Prepend(name));
        // The redirects of a list, a pipeline or a negation are the grammar's; the shell gives them to its last command.
        for (int current = command, parent = tree.Parent(current);
             tree.Kind(parent) is "redirected_statement" && tree.Field(current) == "body"
                || tree.Kind(parent) is "negated_command" or "list" or "pipeline" && tree.IsLastChild(current);
             current = parent, parent = tree.Parent(current))
            if (tree.Kind(parent) == "redirected_statement")
                words.AddRange(tree.Children(parent).SelectMany(redirect => WordsAfter(tree, redirect)));
        words.RemoveAll(word => DescriptorBefore(tree, tree.EndByte(word[^1])) is not null);
        return words;
    }

    /// <summary>The words after a redirect's target or a here-document's delimiter, which the grammar puts in the redirect.</summary>
    private static IEnumerable<int[]> WordsAfter(BashSyntaxTree tree, int redirect) => tree.Kind(redirect) switch
    {
        "heredoc_redirect" => JoinedWords(tree, tree.Children(redirect).Where(child => tree.Field(child) == "argument"))
            .Concat(tree.Children(redirect).SelectMany(child => WordsAfter(tree, child))),
        "file_redirect" => JoinedWords(tree, tree.Children(redirect).Where(child => tree.Field(child) == "destination"))
            .Skip(tree.Children(redirect).Any(child => tree.Kind(child) is ">&-" or "<&-") ? 0 : 1),
        _ => []
    };

    /// <summary>
    /// Whether the words after a statement's redirects are a command of their own: the statement ends in an assignment or a
    /// redirect (<c>A=1 &lt;&lt;EOF cmd</c>, <c>x | A=1 2&gt;file cmd</c>), so no command has them (<see cref="CommandWords"/>).
    /// </summary>
    private static bool HidesCommand(BashSyntaxTree tree, int statement)
    {
        int? last = statement;
        while (last is { } node && tree.Kind(node) is "redirected_statement" or "negated_command" or "list" or "pipeline")
            last = tree.Kind(node) == "redirected_statement" ? tree.ChildByField(node, "body") : tree.Children(node).Last();
        return (last is not { } end || tree.Kind(end) is "variable_assignment" or "variable_assignments")
            && tree.Children(statement).Any(redirect => WordsAfter(tree, redirect).Any());
    }

    /// <summary>
    /// Sibling word nodes as words. The grammar ends a word after a lone $ and at a line continuation (<c>a$/b</c>,
    /// <c>gi\⏎t</c>), so nodes with nothing else between them are one word.
    /// </summary>
    internal static List<int[]> JoinedWords(BashSyntaxTree tree, IEnumerable<int> nodes)
    {
        var words = new List<int[]>();
        var word = new List<int>();
        foreach (var node in nodes)
        {
            if (word.Count > 0 && !Continues(tree.Source.AsSpan(tree.EndByte(word[^1])..tree.StartByte(node))))
            {
                words.Add([.. word]);
                word.Clear();
            }
            word.Add(node);
        }
        if (word.Count > 0) words.Add([.. word]);
        return words;

        static bool Continues(ReadOnlySpan<byte> between)
        {
            while (between.StartsWith("\\\n"u8)) between = between[2..];
            return between.IsEmpty;
        }
    }

    private IReadOnlyList<ShellWord> ExpandBraces(Scope scope, ShellWord word)
    {
        if (!_expandBraces) return [word];
        var reported = scope.State.BraceBudget < 0;
        if (word.ExpandBraces(ref scope.State.BraceBudget) is { } expanded) return expanded;
        if (!reported)
            Opaque(scope, "brace list", word.Source,
                $"The brace lists of this text expand to more than {MaxBraceCharacters} characters, which are not checked. Write fewer words, or use a loop.");
        return [word];
    }

    /// <summary>
    /// The argv words one written word becomes: a bound <c>"$@"</c> splices the positional words; an
    /// unquoted known variable is split on whitespace; anything else is one word.
    /// </summary>
    private static IReadOnlyList<ShellWord> Words(Scope scope, int[] word, bool resolveVariables)
    {
        var tree = scope.Tree;
        if (word is [var node])
        {
            node = Unwrapped(tree, node);
            var expansion = node;
            if (tree.Kind(node) == "string" && tree.NamedChildren(node).Count() == 1) expansion = tree.NamedChildren(node).Single();
            if (tree.Kind(expansion) is "simple_expansion" or "expansion" && ExpandedName(tree, expansion) is ("@", true) or ("*", true)
                && (expansion == node || ExpandedName(tree, expansion) is ("@", true)))
            {
                // "$@" (and unquoted $@/$*) are any number of words.
                if (scope.Resolver().PositionalAt(expansion) is { } positional) return positional;
                return [new([new("", false, true)], tree.Text(node), unknownWordCount: true)];
            }
        }
        var plain = EvaluateWord(tree, word, scope.Resolver());
        if (!plain.Source.Contains('$')) return [plain];
        var known = KnownWords(tree, word, scope.Resolver(variables: true));
        if (resolveVariables) return known;
        return known is [var one] && one.Parts.SequenceEqual(plain.Parts) ? [plain] : [new(plain.Parts, plain.Source) { Resolved = known }];
    }

    /// <summary>The words one written word becomes with the variables that <paramref name="resolver"/> knows: a lone unquoted one is split at blanks.</summary>
    internal static IReadOnlyList<ShellWord> KnownWords(BashSyntaxTree tree, int[] word, ShellWordResolver resolver)
    {
        if (word is [var written] && Unwrapped(tree, written) is var node
            && tree.Kind(node) is "simple_expansion" or "expansion" && ExpandedName(tree, node) is (var name, false)
            && !resolver.Bindings.FieldSeparatorChanged && resolver.Variable(name, node) is { Literal: { } value }
            && value.AsSpan().IndexOfAny(PatternCharacters) < 0)
            return value.Split([' ', '\t', '\n'], StringSplitOptions.RemoveEmptyEntries).Select(ShellWord.FromLiteral).ToArray();
        var whole = EvaluateWord(tree, word, resolver);
        // Unquoted variables that are empty ($x$y) leave no word, and the next word is the command.
        return whole.Literal == "" && whole.Source.AsSpan().IndexOfAny('"', '\'') < 0 ? [] : [whole];
    }

    private static int Unwrapped(BashSyntaxTree tree, int node) =>
        tree.Kind(node) == "command_name" && tree.NamedChildren(node).Count() == 1 ? tree.NamedChildren(node).Single() : node;

    /// <summary>export/declare/local/readonly/typeset/unset: builtins that run no other command.</summary>
    private void ProcessDeclaration(Scope scope, int node)
    {
        var tree = scope.Tree;
        var keyword = tree.Children(node).FirstOrDefault(child => !tree.IsNamed(child));
        if (keyword == 0) return;
        var argv = new List<ShellWord> { ShellWord.FromLiteral(tree.Text(keyword)) };
        foreach (var child in tree.NamedChildren(node)) argv.Add(EvaluateWord(tree, child, scope.Resolver()));
        Emit(scope, argv, tree.Text(node));
    }

    private void Emit(Scope scope, IReadOnlyList<ShellWord> argv, string source)
    {
        var state = scope.State;
        if (state.Commands.Count >= MaxCommands)
        {
            if (!state.CommandLimitReported)
            {
                state.CommandLimitReported = true;
                state.Opaque.Add(new("command count limit", scope.Origin,
                    $"More than {MaxCommands} commands were found. Split the work into smaller scripts.", scope.Origin));
            }
            return;
        }
        state.Commands.Add(new(argv.ToArray(), TextBounds.BoundDiagnostic(source, 500), scope.Origin));
    }

    private void Opaque(Scope scope, string construct, string source, string suggestion)
    {
        ShellOpaqueConstruct opaque = new(construct, TextBounds.BoundDiagnostic(source, 300), suggestion, scope.Origin);
        // Once for a command that is examined for each word of a loop.
        if (scope.State.Opaque.Count == 0 || scope.State.Opaque[^1] != opaque) scope.State.Opaque.Add(opaque);
    }

    /// <summary>Records one simple command and follows wrappers, shells, scripts and file operands.</summary>
    private void Examine(Scope scope, IReadOnlyList<ShellWord> argv, string source)
    {
        // The text is refused for the limit already; functions that call each other would multiply what is left to examine.
        if (scope.State.CommandLimitReported) return;
        // A wrapped command name (sudo "$TOOL" …) is resolved like a direct one.
        if (argv.Count > 0 && argv[0].Resolved is { } resolvedName) argv = [.. resolvedName, .. argv.Skip(1)];
        if (argv.Count == 0) return;
        Emit(scope, argv, source);
        var name = argv[0];
        // An unquoted glob or brace in the command name expands (pathname/brace expansion) before the
        // command runs, so the real program cannot be read; treat it as opaque rather than as a literal. A lone [ or [[ is a test.
        if (name.HasUnquotedGlobOrBrace && name.Literal is not ("[" or "[["))
        {
            Opaque(scope, "command name with a glob or brace", source,
                $"The command name '{name.Source}' contains an unquoted glob or brace that bash expands before running, so the program that runs cannot be checked against the shell and path rules. Write the command name literally.");
            return;
        }
        // An unquoted $IFS splits its word when the command runs (git${IFS}push is two words), so
        // neither the program nor its arguments can be matched as written.
        if (argv.Any(word => word.Parts.Any(part => part.Dynamic && !part.Quoted) && IfsReference().IsMatch(word.Source)))
        {
            Opaque(scope, "word split at run time", source,
                "A word contains an unquoted $IFS, so how the command splits into words is only known when it runs. Write the words separately.");
            return;
        }
        string command;
        var literalName = name.Literal;
        if (literalName is null)
        {
            if (ComputedName(scope, name, source) is not { } known) return;
            command = known;
        }
        else
        {
            command = literalName.Contains('/') ? literalName[(literalName.LastIndexOf('/') + 1)..] : literalName;
            if (!literalName.Contains('/') && scope.Bindings.IsFunction(command))
            {
                Inline(scope, command, argv.Skip(1).ToArray(), source);
                return;
            }
        }
        var arguments = argv.Skip(1).ToArray();
        switch (command)
        {
            case "env":
                UnwrapEnv(scope, arguments, source);
                return;
            case "coproc":
                // coproc [NAME] COMMAND: a simple command runs as written (NAME is only for compounds), and reads what the shell writes to it.
                Continue(scope with { RuntimeInput = true }, SkipAssignments(scope, arguments, source, keyword: true), source);
                return;
            case "mapfile" or "readarray":
                InspectMapfileCallback(scope, arguments, source);
                return;
            case "cd" or "pushd" or "popd":
                RecordDirectoryChange(scope, command, arguments);
                return;
            case "command":
                if (ReadOptions(arguments, [], out var named).Any(option => option.Name is "-v" or "-V")) return;
                Continue(scope, named, source);
                return;
            case "builtin" or "nohup" or "setsid" or "unbuffer" or "chronic":
                Continue(scope, SkipOptions(arguments, []), source);
                return;
            // time and ! take a whole command, also one that starts with a keyword; the grammar reads that as words.
            case "!" or "if" or "then" or "elif" or "else" or "while" or "until" or "do":
                Continue(scope, SkipAssignments(scope, arguments, source, keyword: true), source);
                return;
            case "exec":
                Continue(scope, SkipOptions(arguments, ["-a"]), source);
                return;
            case "time":
                Continue(scope, SkipAssignments(scope, SkipOptions(arguments, ["-f", "--format", "-o", "--output"]), source, keyword: true), source);
                return;
            case "nice":
                Continue(scope, SkipOptions(arguments, ["-n", "--adjustment"]), source);
                return;
            case "ionice":
                // With -p/-P/-u the operands are running processes, not a command.
                if (ReadOptions(arguments, ["-c", "--class", "-n", "--classdata", "-p", "--pid", "-P", "--pgid", "-u", "--uid"],
                        out var scheduled).Any(option => option.Name is "-p" or "--pid" or "-P" or "--pgid" or "-u" or "--uid")) return;
                Continue(scope, scheduled, source);
                return;
            case "stdbuf":
                Continue(scope, SkipOptions(arguments, ["-i", "--input", "-o", "--output", "-e", "--error"]), source);
                return;
            case "doas":
                Continue(scope, SkipOptions(arguments, ["-u", "-C"]), source);
                return;
            case "timeout":
                {
                    var rest = SkipOptions(arguments, ["-s", "--signal", "-k", "--kill-after"]);
                    Continue(scope, rest.Skip(1).ToArray(), source); // the DURATION operand
                    return;
                }
            case "taskset":
                // taskset [options] MASK-OR-LIST command; -c only says how the operand is written.
                if (ReadOptions(arguments, [], out var pinned).Any(option => option.Name is "-p" or "--pid")) return;
                Continue(scope, pinned.Skip(1).ToArray(), source);
                return;
            case "chrt":
                // chrt [options] PRIORITY command; newer versions let policies without one omit the number.
                if (ReadOptions(arguments, ["-T", "--sched-runtime", "-P", "--sched-period", "-D", "--sched-deadline"], out var realtime)
                    .Any(option => option.Name is "-p" or "--pid")) return;
                Continue(scope, realtime.Length > 0 && realtime[0].Literal is { } priority && !priority.All(char.IsAsciiDigit)
                    ? realtime : realtime.Skip(1).ToArray(), source);
                return;
            case "prlimit":
                if (ReadOptions(arguments, ["-p", "--pid", "-o", "--output"], out var limited).Any(option => option.Name is "-p" or "--pid")) return;
                Continue(scope, limited, source);
                return;
            case "strace":
                Continue(scope, SkipOptions(arguments,
                    ["-a", "--columns", "-b", "--detach-on", "-e", "--trace", "--signal", "--status", "--inject", "--fault", "-E", "--env",
                     "-I", "--interruptible", "-o", "--output", "-O", "-p", "--attach", "-P", "--trace-path", "-s", "--string-limit",
                     "-S", "-u", "--user", "-U", "-X", "--const-print-style"]), source);
                return;
            case "ltrace":
                Continue(scope, SkipOptions(arguments,
                    ["-a", "--align", "-A", "-D", "--debug", "-e", "-F", "--config", "-l", "--library", "-n", "--indent", "-o", "--output",
                     "-p", "-s", "-u", "-w", "--where", "-x"]), source);
                return;
            case "unshare":
                Continue(scope, SkipOptions(arguments,
                    ["-S", "--setuid", "-G", "--setgid", "-R", "--root", "-w", "--wd", "-l", "--load-interp", "--map-user", "--map-group",
                     "--map-users", "--map-groups", "--propagation", "--setgroups", "--monotonic", "--boottime"]), source);
                return;
            case "nsenter":
                Continue(scope, SkipOptions(arguments,
                    ["-t", "--target", "-S", "--setuid", "-G", "--setgid", "-W", "--wdns"]), source);
                return;
            case "chroot":
                // chroot [options] NEWROOT [command]; NEWROOT precedes the command.
                Continue(scope, SkipOptions(arguments, ["--groups", "--userspec"]).Skip(1).ToArray(), source);
                return;
            case "busybox":
                // busybox APPLET [args]: the applet is the real command.
                Continue(scope, SkipOptions(arguments, []), source);
                return;
            case "su" or "runuser":
                UnwrapSuUser(scope, command, arguments, source);
                return;
            case "sg":
                UnwrapSg(scope, arguments, source);
                return;
            case "script":
                UnwrapScript(scope, arguments, source);
                return;
            case "parallel":
                UnwrapParallel(scope, arguments, source);
                return;
            case "sudo":
                UnwrapSudo(scope, arguments, source);
                return;
            case "xargs":
                UnwrapXargs(scope, arguments, source);
                return;
            case "find":
                InspectFind(scope, arguments, source);
                return;
            case "flock":
                UnwrapFlock(scope, arguments, source);
                return;
            case "watch":
                UnwrapWatch(scope, arguments, source);
                return;
            case "curl" or "wget":
                CollectDownloadOutputs(scope, command, arguments);
                break;
            case "git":
                InspectGitGlobalOptions(scope, arguments, source);
                break;
            case "eval":
                AnalyzeCode(scope, SkipOptions(arguments, []), source, "eval",
                    "Run the command directly instead of through eval; if it must be built at run time, write it to a workspace script and run the script.");
                return;
            case "trap":
                {
                    ReadOptions(arguments, [], out var handler);
                    if (handler.Length > 1 && handler[0].Literal is not "-")
                        AnalyzeCode(scope, [handler[0]], source, "trap handler",
                            "Write the trap handler literally, or put it in a function defined in the same command.");
                    return;
                }
            case "source" or ".":
                // Without operands a sourced script sees the caller's parameters.
                if (arguments.Length > 0)
                    InspectScript(scope, arguments[0], source, "sourced script",
                        arguments.Length > 1 ? arguments.Skip(1).ToArray() : scope.Resolver().PositionalAt(scope.Command));
                return;
            // An option turned off again counts too: rare, and it only makes the analysis stricter.
            case "shopt" or "set":
                foreach (var word in arguments.TakeWhile(word => word.Literal is not "--"))
                {
                    SetShellOption(scope.State, word.Literal);
                    if (word.Literal is "keyword" or ['-', not '-', ..] && word.Literal.Contains('k')) KeywordAssignments(scope, source);
                }
                return;
            case "alias":
                // An alias definition (NAME=VALUE) only rewrites a command when expansion is on.
                if (arguments.Any(word => word.Literal is { } literal && !literal.StartsWith('-') && literal.IndexOf('=') > 0))
                    scope.State.AliasDefinitions.Add((TextBounds.BoundDiagnostic(source, 200), scope.Origin));
                return;
        }
        if (Shells.Contains(command))
        {
            InspectShell(scope, command, arguments, source);
            return;
        }
        if (literalName?.Contains('/') == true)
            InspectScript(scope, name, source, "script run by path", arguments, requireShellInterpreter: true);
        CollectOperandPaths(scope, command, arguments);
    }

    // mapfile/readarray -C CALLBACK evaluates CALLBACK (with index and line appended) as shell code.
    private void InspectMapfileCallback(Scope scope, IReadOnlyList<ShellWord> arguments, string source)
    {
        for (var index = 0; index < arguments.Count && IsOption(arguments[index]); index++)
        {
            var flags = arguments[index].Literal!.AsSpan(1);
            for (var position = 0; position < flags.Length; position++)
            {
                if (!"dnOsucC".Contains(flags[position])) continue;
                var attached = flags[(position + 1)..];
                ShellWord? value = attached.Length > 0 ? ShellWord.FromLiteral(attached.ToString())
                    : index + 1 < arguments.Count ? arguments[++index] : null;
                if (flags[position] == 'C' && value is not null)
                    AnalyzeCode(scope, [value], source, "mapfile callback",
                        "Write the callback literally, or process the lines in a loop instead of a callback.");
                break;
            }
        }
    }

    private const int MaxDirectoryLength = 8192; // Twice PATH_MAX, beyond which a cd fails.

    // cd/pushd change the directory later relative paths resolve from; the analysis resolves
    // scripts from the root and from every literal directory the text may have changed to.
    private void RecordDirectoryChange(Scope scope, string command, IReadOnlyList<ShellWord> arguments)
    {
        var state = scope.State;
        var operands = arguments.SkipWhile(word => command == "cd" ? IsOption(word) : word.Literal is "-n").ToArray();
        if (command == "popd" || operands.Length > 1) { state.ComputedDirectoryChange = true; return; }
        // An unquoted glob names a directory only the shell knows.
        var target = operands.Length == 0 ? (command == "cd" ? "~" : null) : operands[0].HasUnquotedGlob ? null : operands[0].PathLiteral;
        if (target is null or "-" || target.StartsWith('+') || target.StartsWith('-')) { state.ComputedDirectoryChange = true; return; }
        string? relative;
        if (target == "~" || target.StartsWith("~/", StringComparison.Ordinal)) relative = state.HomeAssigned ? null : ".home" + target[1..];
        else if (target.StartsWith('/')) relative = _root is null ? null : WorkspaceRelative(target, _root);
        else relative = state.DirectoryChanges.Count > 0 ? state.DirectoryChanges[^1] + "/" + target : target;
        if (relative is not { Length: <= MaxDirectoryLength } || NormalizeRelative(relative) is not { } normalized) { state.ComputedDirectoryChange = true; return; }
        if (!state.DirectoryChanges.Contains(normalized)) state.DirectoryChanges.Add(normalized);
    }

    // A word that expands IFS and has an unquoted run-time part (quoting is per part, so a quoted
    // "${IFS}" next to another unquoted value also counts: rare, and refusal is the safe side).
    [System.Text.RegularExpressions.GeneratedRegex(@"\$\{?[#!]?IFS(?:$|[^A-Za-z0-9_])", System.Text.RegularExpressions.RegexOptions.CultureInvariant)]
    private static partial System.Text.RegularExpressions.Regex IfsReference();

    private static readonly HashSet<string> CodeRunningCommands = new(StringComparer.Ordinal)
    {
        "env", "command", "builtin", "nohup", "setsid", "unbuffer", "chronic", "exec", "time", "nice", "ionice", "stdbuf",
        "doas", "timeout", "sudo", "xargs", "find", "flock", "watch", "eval", "trap", "source", ".",
        "taskset", "chrt", "prlimit", "strace", "ltrace", "unshare", "nsenter", "chroot", "busybox",
        "su", "runuser", "sg", "script", "parallel",
        "bash", "sh", "dash", "zsh", "ksh", "ash", "mksh", "rbash"
    };
    private static readonly string[] ShellScriptExtensions = [".sh", ".bash", ".ksh", ".zsh", ".dash"];

    /// <summary>
    /// A command name only partly known at analysis time. Returns the command to examine when its
    /// basename is a literal wrapper or shell; null after recording it as a normal command (rules
    /// then match it as a possible match) or as opaque.
    /// </summary>
    private string? ComputedName(Scope scope, ShellWord name, string source)
    {
        var elements = name.CommandElements();
        var slash = Array.FindLastIndex(elements, element => element is { Kind: WordElementKind.Char, Char: '/' });
        var basename = elements[(slash + 1)..];
        var basenameLiteral = basename.All(element => element.Kind == WordElementKind.Char)
            ? new string(basename.Select(element => element.Char).ToArray()) : null;
        var unknownName = $"The command name '{name.Source}' is only known when it runs. Write the command name literally, or loop over literal names: for t in node npm; do $t --version; done. For anything else, write a script with explicit branches (if/case) and run that script.";
        if (name.IsFullyDynamic || name.UnknownWordCount)
        {
            Opaque(scope, "command name computed at run time", source, unknownName);
            return null;
        }
        if (basenameLiteral is not null)
        {
            if (CodeRunningCommands.Contains(basenameLiteral)) return basenameLiteral;
            if (ShellScriptExtensions.Any(extension => basenameLiteral.EndsWith(extension, StringComparison.Ordinal)))
                Opaque(scope, "script path computed at run time", source,
                    $"The script '{name.Source}' is found only when it runs, so it cannot be inspected. Name it by a literal workspace path.");
            else
                CollectOperandPaths(scope, basenameLiteral, []);
            return null;
        }
        if (CodeRunningCommands.Any(command => CouldName(elements, command)))
            Opaque(scope, "command name computed at run time", source,
                unknownName + " It could name a shell or command wrapper, whose commands could then not be checked.");
        else if (slash >= 0 || ShellScriptExtensions.Any(extension => EndsWithLiteral(elements, extension)))
            Opaque(scope, "script path computed at run time", source,
                $"The program '{name.Source}' is found only when it runs, so it cannot be inspected. Name it by a literal workspace path.");
        return null;

        static bool CouldName(WordElement[] word, string command)
        {
            var literal = command.Select(character => new GlobElement(GlobElementKind.Char, character)).ToList();
            return GlobMatcher.Match(literal, word, holesMayBeAnyText: true)
                || GlobMatcher.Match([new(GlobElementKind.AnyPath), new(GlobElementKind.Char, '/'), .. literal], word, holesMayBeAnyText: true);
        }

        static bool EndsWithLiteral(WordElement[] word, string suffix) =>
            word.Length >= suffix.Length && word[^suffix.Length..].Select(element => element.Kind == WordElementKind.Char ? element.Char : '\0')
                .SequenceEqual(suffix);
    }

    /// <summary>
    /// A call of a function defined in this text: the commands of its body that use its
    /// parameters are analysed with the call's words bound to $@, $1, … (bounded nesting).
    /// </summary>
    private void Inline(Scope scope, string function, IReadOnlyList<ShellWord> arguments, string source)
    {
        if (scope.InlineDepth >= MaxInlineDepth)
        {
            Opaque(scope, "function nesting limit", source,
                $"Functions calling functions more than {MaxInlineDepth} levels deep with their arguments cannot be analysed. Flatten the calls.");
            return;
        }
        var bound = arguments.Count <= MaxPositionalWords && !arguments.Any(word => word.UnknownWordCount);
        foreach (var definition in scope.Bindings.FunctionDefinitions(function))
        {
            scope.Inlined.Add(definition);
            var inner = scope with
            {
                Positional = bound && !scope.Bindings.ChangesPositional(definition) ? arguments : null,
                PositionalOwner = definition,
                InlineDepth = scope.InlineDepth + 1,
                Wrappers = 0,
            };
            foreach (var command in scope.Bindings.DeferredCommands(definition)) ProcessCommand(inner, command);
        }
    }

    private static readonly string[] CurlValuedOptions =
    [
        "-o", "--output", "--output-dir", "-A", "-b", "-c", "-C", "-d", "-D", "-e", "-E", "-F", "-H", "-K", "-m", "-P", "-Q", "-r",
        "-t", "-T", "-u", "-U", "-w", "-x", "-X", "-y", "-Y", "-z"
    ];
    private static readonly string[] WgetValuedOptions =
    [
        "-O", "--output-document", "-P", "--directory-prefix", "-a", "-A", "-B", "-D", "-e", "-i", "-I", "-l", "-o", "-Q", "-R", "-t",
        "-T", "-U", "-w", "-X"
    ];

    /// <summary>Files written by curl -o/--output and wget -O/--output-document, and those named after their URL.</summary>
    private static void CollectDownloadOutputs(Scope scope, string command, IReadOnlyList<ShellWord> arguments)
    {
        var curl = command == "curl";
        var options = ReadOptions(arguments, curl ? CurlValuedOptions : WgetValuedOptions, out var urls, permute: true);
        var named = options.Where(option => option.Name == (curl ? "-o" : "-O") || option.Name == (curl ? "--output" : "--output-document")).ToArray();
        foreach (var option in named)
            if (option.Value is { Literal: not "-" } file)
                scope.State.Paths.Add(new(file, PathAccess.Write, $"{command} {option.Name}", scope.Origin));
        if (curl ? !options.Any(option => option.Name is "-O" or "--remote-name" or "--remote-name-all") : named.Length > 0) return;
        var directory = options.LastOrDefault(option => option.Name is "--output-dir" or "--directory-prefix" || !curl && option.Name == "-P").Value?.Literal;
        foreach (var url in urls)
            if (url.Literal?.Split('?', '#')[0] is { } location && location.LastIndexOf('/') is var slash && slash < location.Length - 1)
                scope.State.PlacedFiles.Add((directory is null ? "" : directory + "/") + location[(slash + 1)..]);
    }

    private void Continue(Scope scope, IReadOnlyList<ShellWord> argv, string source)
    {
        if (argv.Count == 0) return;
        if (scope.Wrappers + 1 > MaxWrappers)
        {
            Opaque(scope, "wrapper nesting limit", source, "Remove nested command wrappers.");
            return;
        }
        Examine(scope with { Wrappers = scope.Wrappers + 1 }, argv, source);
    }

    private static bool IsOption(ShellWord word) =>
        word.Literal is { Length: > 1 } literal && literal[0] == '-' && literal != "--";

    /// <param name="Name">The option as the caller names it: <c>-s</c>, or the full long name.</param>
    /// <param name="Next">The index of the word after the option and its value.</param>
    private readonly record struct CommandOption(string Name, ShellWord? Value, int Next);

    /// <summary>
    /// Reads options as getopt_long does, so an option's value is never taken for the command it precedes (the fail-open
    /// this guards). <paramref name="valued"/> lists the options that take a value, short (<c>-s</c>) and long
    /// (<c>--signal</c>): the rest of the word or, when nothing is attached, the next word. A short option listed with
    /// <c>?</c> (<c>-i?</c>) takes only an attached value; an optional long one (<c>--replace[=R]</c>) is not listed. A long
    /// option without a value is listed with <c>!</c> (<c>--tag!</c>) when a listed one (<c>--tagstring</c>) starts with it.
    /// Reading stops at the first operand, or with <paramref name="permute"/> at <c>--</c>.
    /// </summary>
    private static List<CommandOption> ReadOptions(IReadOnlyList<ShellWord> arguments, string[] valued, out ShellWord[] operands,
        bool permute = false)
    {
        var options = new List<CommandOption>();
        var others = new List<ShellWord>();
        var index = 0;
        while (index < arguments.Count)
        {
            var word = arguments[index];
            // A word with a run-time part (-P"$(nproc)", --user=$name) is read as far as its text is known.
            var text = word.Literal ?? (word.Parts is [{ Dynamic: false } head, ..] ? head.Text : "");
            if (text == "--" && word.IsLiteral)
            {
                index++;
                break;
            }
            if (!text.StartsWith('-') || word.IsLiteral && text.Length == 1)
            {
                if (!permute) break;
                others.Add(word);
                index++;
                continue;
            }
            index++;
            if (text.StartsWith("--", StringComparison.Ordinal))
            {
                var equals = text.IndexOf('=');
                var name = equals >= 0 ? text[..equals] : text;
                // GNU getopt_long also accepts an unambiguous prefix (--sig for --signal).
                var option = valued.Contains(name, StringComparer.Ordinal) || name.Length == 2 ? name
                    : valued.Contains(name + "!", StringComparer.Ordinal) ? null
                    : valued.FirstOrDefault(candidate => candidate.StartsWith(name, StringComparison.Ordinal));
                var value = equals >= 0 ? Tail(word, equals + 1)
                    : option is not null && word.IsLiteral && index < arguments.Count ? arguments[index++] : null;
                options.Add(new(option ?? name, value, index));
                continue;
            }
            for (var position = 1; position < text.Length; position++)
            {
                var flag = "-" + text[position];
                var optional = valued.Contains(flag + "?", StringComparer.Ordinal);
                if (!optional && !valued.Contains(flag, StringComparer.Ordinal))
                {
                    options.Add(new(flag, null, index));
                    continue;
                }
                var attached = position < text.Length - 1 || !word.IsLiteral;
                var value = attached ? Tail(word, position + 1) : !optional && index < arguments.Count ? arguments[index++] : null;
                options.Add(new(flag, value, index));
                break;
            }
        }
        operands = [.. others, .. arguments.Skip(index)];
        return options;

        static ShellWord Tail(ShellWord word, int characters) =>
            word.Literal is { } literal ? ShellWord.FromLiteral(literal[characters..]) : Strip(word, characters);
    }

    /// <summary>The words after the leading options (<see cref="ReadOptions"/>).</summary>
    private static ShellWord[] SkipOptions(IReadOnlyList<ShellWord> arguments, string[] valued)
    {
        ReadOptions(arguments, valued, out var operands);
        return operands;
    }

    /// <summary>
    /// Skips the NAME=value words before the command env or sudo runs, checking each like an assignment. After a
    /// <paramref name="keyword"/> (<c>time A=1 cmd</c>) only what Bash reads as an assignment is one: <c>./a=b</c> is a command.
    /// </summary>
    private ShellWord[] SkipAssignments(Scope scope, ShellWord[] words, string source, bool keyword = false)
    {
        var count = 0;
        for (; count < words.Length && (keyword ? AssignmentWord().IsMatch(words[count].Source)
                   : words[count].Parts.Any(part => !part.Dynamic && part.Text.Contains('='))); count++)
            if (words[count].Parts is [{ Dynamic: false } head, ..] && head.Text.IndexOf('=') is > 0 and var equals)
                CheckStartupVariable(scope, head.Text[..equals], source, Strip(words[count], equals + 1));
        return words[count..];
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_]*(?:\[[^\]]*\])?\+?=", System.Text.RegularExpressions.RegexOptions.CultureInvariant)]
    private static partial System.Text.RegularExpressions.Regex AssignmentWord();

    private void UnwrapEnv(Scope scope, IReadOnlyList<ShellWord> arguments, string source)
    {
        var options = ReadOptions(arguments, ["-u", "--unset", "-C", "--chdir", "-S", "--split-string", "-a", "--argv0"], out var rest);
        if (options.FirstOrDefault(option => option.Name is "-S" or "--split-string") is { Value: { } code } split)
        {
            // env splits the string into words, at \_ too, and reads them, options and assignments first, with the words that follow.
            if (code.Literal is { } text) code = ShellWord.FromLiteral(EnvEscape().Replace(text, escape => escape.Value == "\\_" ? " " : escape.Value));
            AnalyzeCode(scope, [ShellWord.FromLiteral("env"), code, .. arguments.Skip(split.Next).Select(QuotedCode)], source, "env -S",
                "Run the command directly instead of through env -S.");
            return;
        }
        if (rest is [{ Literal: "-" }, ..]) rest = rest[1..]; // the older spelling of -i
        Continue(scope, SkipAssignments(scope, rest, source), source);
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"\\.", System.Text.RegularExpressions.RegexOptions.CultureInvariant)]
    private static partial System.Text.RegularExpressions.Regex EnvEscape();

    /// <summary>A word that stays one word in the code it is added to (<c>env -S sh -c 'git push'</c>).</summary>
    private static ShellWord QuotedCode(ShellWord word) =>
        word.CodeWithInput is null && (word.Resolved is [var known] ? known : word).Literal is { } text
            ? ShellWord.FromLiteral("'" + text.Replace("'", "'\\''", StringComparison.Ordinal) + "'") : word;

    private void UnwrapSudo(Scope scope, IReadOnlyList<ShellWord> arguments, string source)
    {
        var options = ReadOptions(arguments,
            ["-u", "--user", "-g", "--group", "-h", "--host", "-p", "--prompt", "-C", "--close-from", "-D", "--chdir", "-R", "--chroot",
             "-r", "--role", "-t", "--type", "-T", "--command-timeout", "-U", "--other-user"], out var rest);
        rest = SkipAssignments(scope, rest, source);
        if (!options.Any(option => option.Name is "-s" or "--shell" or "-i" or "--login")) Continue(scope, rest, source);
        else if (rest.Length > 0)
            AnalyzeCode(scope, [rest[0], .. rest.Skip(1).Select(QuotedCode)], source, "sudo -s/-i command", "Run the command without sudo's shell option.");
        else InspectShellInput(scope, "sh", source);
    }

    private void UnwrapSuUser(Scope scope, string command, IReadOnlyList<ShellWord> arguments, string source)
    {
        string[] valued =
        [
            "-c", "--command", "-C", "--session-command", "-g", "--group", "-G", "--supp-group", "-s", "--shell", "-u", "--user",
            "-w", "--whitelist-environment"
        ];
        // runuser -u USER -- command (and su with --user) run the command directly, not a shell.
        if (ReadOptions(arguments, valued, out var direct).Any(option => option.Name is "-u" or "--user"))
        {
            Continue(scope, direct, source);
            return;
        }
        // Every other form starts the target user's shell: with a command string, or with the words after the user name.
        var options = ReadOptions(arguments, valued, out var operands, permute: true);
        if (options.LastOrDefault(option => option.Name is "-c" or "--command" or "-C" or "--session-command").Value is { } code)
            AnalyzeCode(scope, [code], source, $"{command} -c command",
                $"Pass the command to {command} as separate words after '--' instead of a -c string.");
        else
            InspectShell(scope, "sh", operands.SkipWhile(word => word.Literal == "-").Skip(1).ToArray(), source);
    }

    private void UnwrapSg(Scope scope, IReadOnlyList<ShellWord> arguments, string source)
    {
        // sg [-] group [[-c] command]: without a command it starts a shell.
        var rest = arguments.Skip(arguments.Count > 0 && arguments[0].Literal is "-" or "-l" ? 2 : 1).ToArray();
        if (rest.Length > 1 && rest[0].Literal == "-c") rest = rest[1..];
        if (rest.Length > 0)
            AnalyzeCode(scope, [rest[0]], source, "sg -c command",
                "Pass the command to sg with -c as a literal string, or run it without sg.");
        else InspectShellInput(scope, "sh", source);
    }

    private void UnwrapScript(Scope scope, IReadOnlyList<ShellWord> arguments, string source)
    {
        // script -c COMMAND logs one command; without -c it logs a shell.
        var options = ReadOptions(arguments,
            ["-c", "--command", "-I", "--log-in", "-O", "--log-out", "-B", "--log-io", "-T", "--log-timing", "-t?", "-m",
             "--logging-format", "-E", "--echo", "-o", "--output-limit"], out _, permute: true);
        if (options.LastOrDefault(option => option.Name is "-c" or "--command").Value is { } code)
            AnalyzeCode(scope, [code], source, "script -c command",
                "Pass the command to script with -c as a literal string.");
        else InspectShellInput(scope, "sh", source);
    }

    private void UnwrapParallel(Scope scope, IReadOnlyList<ShellWord> arguments, string source)
    {
        var options = ReadOptions(arguments,
            ["-a", "--arg-file", "--arg-file-sep", "--arg-sep", "--basefile", "--bf", "--bin", "--block", "--block-timeout", "-C", "--colsep",
             "--compress!", "--compress-program", "--ctag!", "--ctagstring", "-d", "--decompress-program", "--delimiter", "--delay", "-E",
             "--env", "--filter", "--group!", "--group-by", "--halt", "--header", "-I", "--id", "-j", "-J", "--jobs", "--joblog", "-L",
             "--limit", "--load", "--memfree", "--memsuspend", "-n", "--max-args", "-N", "--max-replace-args", "--nice", "-P",
             "--max-procs", "--parens", "--process-slot-var", "--profile", "--recend", "--recstart", "--results", "--retries", "--return",
             "--rpl", "--rsync-opts", "-s", "--max-chars", "-S", "--semaphore!", "--semaphore-name", "--semaphorename", "--semaphore-timeout", "--semaphoretimeout", "--shard",
             "--sql-and-worker", "--sqlmaster", "--sqlworker", "--ssh", "--sshdelay", "--sshlogin", "--slf", "--sshloginfile", "--st",
             "--tag!", "--tagstring", "--tempdir", "--template", "--term-seq", "--termseq", "--tf", "--timeout", "--tmpdir", "--tmpl", "--total-jobs",
             "--transfer!", "--transferfile", "--trc", "--trim", "-U", "--wd", "-W", "--workdir"], out var rest);
        var token = options.LastOrDefault(option => option.Name == "-I").Value?.Literal is { Length: > 0 } named
            ? new System.Text.RegularExpressions.Regex(ParallelInput() + "|" + System.Text.RegularExpressions.Regex.Escape(named))
            : ParallelInput();
        // The command template ends at the first ':::'/'::::' argument source; parallel appends input.
        var template = rest.TakeWhile(word => word.Literal is not (":::" or "::::" or ":::+" or "::::+")).ToArray();
        if (template.Length == 0)
            Opaque(scope, "commands parallel reads from its input", source,
                "Give parallel a literal command before its input, so the commands it runs can be checked.");
        // One word is the whole command line, which parallel runs through a shell.
        else if (template is [{ Literal: { } line }] && line.AsSpan().IndexOfAny(" \t\n;|&") >= 0)
            AnalyzeCode(scope, [ShellWord.FromLiteral(template[0].WithInput(token).CodeWithInput ?? line + " \"$@\"")], source, "parallel command",
                "Write parallel's command literally.");
        else Continue(scope with { RuntimeInput = true }, AppendInput(template, token), source);
    }

    // {}, {.}, {2}, {/.}, {name}, {= perl =}: what parallel replaces with its input.
    [System.Text.RegularExpressions.GeneratedRegex(@"\{(?:=[^{}]*=|[^{}\s]*)\}", System.Text.RegularExpressions.RegexOptions.CultureInvariant)]
    private static partial System.Text.RegularExpressions.Regex ParallelInput();

    /// <summary>A command with run-time input in the places marked by <paramref name="token"/>, or after its last word.</summary>
    private static ShellWord[] AppendInput(ShellWord[] command, System.Text.RegularExpressions.Regex token)
    {
        var placed = command.Select(word => word.WithInput(token)).ToArray();
        return placed.Zip(command).Any(pair => !ReferenceEquals(pair.First, pair.Second)) ? placed : [.. command, ShellWord.RuntimeArgument];
    }

    private void UnwrapXargs(Scope scope, IReadOnlyList<ShellWord> arguments, string source)
    {
        var options = ReadOptions(arguments,
            ["-a", "--arg-file", "-d", "--delimiter", "-E", "-e?", "-I", "-i?", "-L", "-l?", "-n", "--max-args",
             "-P", "--max-procs", "--process-slot-var", "-s", "--max-chars"], out var rest);
        // xargs appends input words, and -I substitutes them, at run time.
        var argv = rest.Length == 0 ? [ShellWord.FromLiteral("echo")] : rest;
        var replacement = options.LastOrDefault(option => option.Name is "-I" or "-i" or "--replace");
        if (replacement.Name is null)
        {
            Continue(scope, [.. argv, ShellWord.RuntimeArgument], source);
            return;
        }
        var token = replacement.Value is null ? FindInput()
            : replacement.Value.Literal is { Length: > 0 } text ? new System.Text.RegularExpressions.Regex(System.Text.RegularExpressions.Regex.Escape(text)) : null;
        Continue(scope, token is null ? argv : argv.Select(word => word.WithInput(token)).ToArray(), source);
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"\{\}")]
    private static partial System.Text.RegularExpressions.Regex FindInput();

    private void InspectFind(Scope scope, IReadOnlyList<ShellWord> arguments, string source)
    {
        var starts = new List<ShellWord>();
        var index = 0;
        // Link and debug options precede the start paths.
        while (index < arguments.Count && arguments[index].Literal is { } option
               && (option is "-H" or "-L" or "-P" or "-D" || option.StartsWith("-O", StringComparison.Ordinal)))
            index += option == "-D" ? 2 : 1;
        while (index < arguments.Count && arguments[index].Literal is not ("(" or "!" or ",")
               && !(arguments[index].Parts is [{ Dynamic: false } first, ..] && first.Text.StartsWith('-')))
            starts.Add(arguments[index++]);
        if (starts.Count == 0) starts.Add(ShellWord.FromLiteral("."));
        for (; index < arguments.Count; index++)
        {
            var literal = arguments[index].Literal;
            if (literal == "-delete")
            {
                foreach (var start in starts)
                    scope.State.Paths.Add(new(start, PathAccess.Write, "find -delete", scope.Origin));
            }
            else if (literal is "-exec" or "-execdir" or "-ok" or "-okdir")
            {
                var argv = new List<ShellWord>();
                for (index++; index < arguments.Count; index++)
                {
                    var current = arguments[index];
                    if (current.Literal is ";" or "+") break;
                    argv.Add(current.WithInput(FindInput()));
                }
                Continue(scope, argv, source);
            }
        }
        foreach (var start in starts)
            scope.State.Paths.Add(new(start, PathAccess.Read, "find start path", scope.Origin));
    }

    private void UnwrapFlock(Scope scope, IReadOnlyList<ShellWord> arguments, string source)
    {
        var options = ReadOptions(arguments,
            ["-E", "--conflict-exit-code", "-w", "--wait", "--timeout", "-c", "--command"], out var rest);
        if (options.FirstOrDefault(option => option.Name is "-c" or "--command").Value is { } code)
        {
            AnalyzeCode(scope, [code], source, "flock -c",
                "Pass the command to flock as separate words instead of a string.");
            return;
        }
        // flock LOCKFILE [-c STRING | COMMAND ...]; a lone descriptor locks without running.
        rest = rest.Skip(1).ToArray();
        if (rest.Length > 1 && rest[0].Literal is "-c" or "--command")
            AnalyzeCode(scope, [rest[1]], source, "flock -c",
                "Pass the command to flock as separate words instead of a string.");
        else
            Continue(scope, rest, source);
    }

    private void UnwrapWatch(Scope scope, IReadOnlyList<ShellWord> arguments, string source)
    {
        var options = ReadOptions(arguments, ["-n", "--interval", "-q", "--equexit", "-s", "--shotsdir", "-d?"], out var rest);
        if (rest.Length == 0) return;
        if (options.Any(option => option.Name is "-x" or "--exec")) Continue(scope, rest, source);
        else AnalyzeCode(scope, rest, source, "watch command",
            "Pass the command to watch with -x as separate words.");
    }

    /// <summary>Analyses text that a builtin or wrapper runs as shell code.</summary>
    private void AnalyzeCode(Scope scope, IReadOnlyList<ShellWord> words, string source, string construct, string suggestion)
    {
        if (words.Count == 0) return;
        words = words.SelectMany(word => word.Resolved ?? [word]).ToArray();
        if (words.Any(word => !word.IsLiteral && word.CodeWithInput is null))
        {
            Opaque(scope, construct + " of text computed at run time", source, suggestion);
            return;
        }
        if (scope.Depth + 1 > MaxDepth)
        {
            Opaque(scope, "nesting limit", source,
                $"Shell code nested more than {MaxDepth} levels deep (bash -c, eval, scripts) cannot be analysed. Flatten it into one script.");
            return;
        }
        var code = string.Join(' ', words.Select(word => word.CodeWithInput ?? word.Literal));
        AnalyzeSource(Encoding.UTF8.GetBytes(code), $"{construct} in {scope.Origin}", scope.Depth + 1, scope.State,
            runtimeInput: HasRuntimeInput(scope));
    }

    private void InspectShell(Scope scope, string shell, IReadOnlyList<ShellWord> arguments, string source)
    {
        var index = 0;
        var commandString = false;
        var readStdin = false;
        bool interactive = false, login = false, noRc = false, noProfile = false;
        ShellWord? rcFile = null;
        while (index < arguments.Count)
        {
            var literal = arguments[index].Literal;
            if (literal is null) break;
            if (literal is "--" or "-")
            {
                index++;
                break;
            }
            if (literal.Length < 2 || literal[0] is not ('-' or '+')) break;
            if (literal.StartsWith("--", StringComparison.Ordinal))
            {
                interactive |= literal == "--interactive";
                login |= literal == "--login";
                noRc |= literal == "--norc";
                noProfile |= literal == "--noprofile";
                if (literal == "--posix") SetShellOption(scope.State, "posix");
                if (literal is "--rcfile" or "--init-file" && index + 1 < arguments.Count) rcFile = arguments[index + 1];
                index += literal is "--rcfile" or "--init-file" ? 2 : 1;
                continue;
            }
            var flags = literal.AsSpan(1);
            // Bash reads +c, +s and +l like -c, -s and -l.
            commandString |= flags.Contains('c');
            readStdin |= flags.Contains('s');
            interactive |= literal[0] == '-' && flags.Contains('i');
            login |= flags.Contains('l');
            index++;
            // Each o and O (also after +) takes one of the next words as an option name.
            if (literal[0] == '-' && flags.Contains('k')) KeywordAssignments(scope, source);
            foreach (var flag in flags)
                if (flag is 'o' or 'O' && index < arguments.Count)
                {
                    if (arguments[index].Literal == "keyword") KeywordAssignments(scope, source);
                    SetShellOption(scope.State, arguments[index++].Literal);
                }
        }
        // An interactive shell expands aliases by default, so an alias defined and used in its own
        // code (bash -i -c '…') rewrites a later command's name just as `shopt -s expand_aliases` does. The other shells
        // expand them always.
        if (interactive || shell != "bash") scope.State.ExpandAliases = true;
        // An interactive bash runs its rc file (~/.bashrc, or --rcfile) and a login shell its profile
        // (~/.bash_profile, ~/.bash_login, ~/.profile) before any command. HOME is the root's .home,
        // which commands can write, so those files are inspected like sourced scripts (a missing
        // one runs nothing; one written by the same command is opaque). $ENV is refused where assigned.
        if (_scripts is not null)
        {
            var startup = new List<ShellWord>();
            if (login && !noProfile)
                startup.AddRange((shell == "bash" ? new[] { ".bash_profile", ".bash_login", ".profile" } : [".profile"])
                    .Select(name => ShellWord.FromLiteral(".home/" + name)));
            if (interactive && !noRc && shell == "bash") startup.Add(rcFile ?? ShellWord.FromLiteral(".home/.bashrc"));
            if (startup.Count > 0) scope.State.HomeScript ??= (TextBounds.BoundDiagnostic(source, 300), scope.Origin);
            foreach (var file in startup)
                InspectScriptAt(scope, [file], source, $"{shell} startup file", null, requireShellInterpreter: true);
        }
        var operands = arguments.Skip(index).ToArray();
        if (commandString)
        {
            if (operands.Length == 0) return;
            AnalyzeCode(scope, [operands[0]], source, $"{shell} -c",
                $"Pass a literal command string to {shell} -c, or write the commands to a workspace script and run it with {shell} <script>.");
            return;
        }
        if (operands.Length > 0 && !readStdin)
        {
            InspectScript(scope, operands[0], source, $"{shell} script", operands.Skip(1).ToArray());
            return;
        }
        InspectShellInput(scope, shell, source);
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"\\(?:([$`\\])|\n)", System.Text.RegularExpressions.RegexOptions.CultureInvariant)]
    private static partial System.Text.RegularExpressions.Regex HereDocumentEscape();

    /// <summary>A shell that reads its commands from standard input.</summary>
    private void InspectShellInput(Scope scope, string shell, string source)
    {
        var tree = scope.Tree;
        var (input, runtime) = StandardInput(scope, scope.Command);
        if (input is { } redirect)
        {
            switch (tree.Kind(redirect))
            {
                case "herestring_redirect":
                    {
                        var value = tree.NamedChildren(redirect).LastOrDefault();
                        if (value == 0 || tree.Kind(value) is "file_descriptor") return; // 0 (the root) means none.
                        AnalyzeCode(scope, [EvaluateWord(tree, value)], source, $"{shell} here-string",
                            $"Write the here-string literally, or pass the commands to {shell} -c.");
                        return;
                    }
                case "heredoc_redirect":
                    {
                        var start = tree.Children(redirect).FirstOrDefault(child => tree.Kind(child) == "heredoc_start");
                        var body = tree.Children(redirect).FirstOrDefault(child => tree.Kind(child) == "heredoc_body");
                        if (body == 0) return; // No body node (index 0 is the root): an empty here-document runs nothing.
                        var quoted = start > 0 && IsQuotedDelimiter(tree, start);
                        var dynamic = !quoted && tree.NamedChildren(body).Any(child => tree.Kind(child) is not "heredoc_content");
                        if (dynamic)
                        {
                            Opaque(scope, $"{shell} here-document with expansions", source,
                                $"Quote the here-document delimiter (<<'EOF') so its text is literal, or write the commands to a workspace script.");
                            return;
                        }
                        if (scope.Depth + 1 > MaxDepth)
                        {
                            Opaque(scope, "nesting limit", source, "Flatten the nested shell code into one script.");
                            return;
                        }
                        // Without quotes around the delimiter a backslash still escapes these.
                        var text = quoted ? tree.Text(body) : HereDocumentEscape().Replace(tree.Text(body), "$1");
                        AnalyzeSource(Encoding.UTF8.GetBytes(text), $"{shell} here-document in {scope.Origin}",
                            scope.Depth + 1, scope.State);
                        return;
                    }
                default:
                    if (IsEmptyInput(tree, redirect)) return;
                    Opaque(scope, $"{shell} reading commands from a file", source,
                        $"Run the file as a script ({shell} <file>) so it can be inspected.");
                    return;
            }
        }
        if (runtime)
            Opaque(scope, $"commands piped into {shell}", source,
                $"Do not pipe text into {shell}. Write the commands to a workspace script and run it with {shell} <script>, or pass a literal string to {shell} -c.");
    }

    /// <summary>
    /// What a command reads as its standard input: the redirect that sets it (its own, or of a statement around it),
    /// run-time text (a pipe, or what this text itself inherits), or neither.
    /// </summary>
    private static (int? Redirect, bool Runtime) StandardInput(Scope scope, int command)
    {
        var tree = scope.Tree;
        if (StdinRedirect(tree, command) is { } own) return (own, false);
        for (int current = command, parent = tree.Parent(current); parent >= 0; current = parent, parent = tree.Parent(current))
            switch (tree.Kind(parent))
            {
                case "redirected_statement" when tree.Field(current) == "body" && StdinRedirect(tree, parent) is { } around:
                    return (around, false);
                // The pipe after a here-document's delimiter (cat <<EOF | bash) is a pipeline that starts with the bar.
                case "pipeline" when tree.NamedChildren(parent).First() != current || !tree.IsNamed(tree.Children(parent).First()):
                case "process_substitution" when tree.Text(parent).StartsWith('>'):
                    return (null, true);
                // Any call of the function can give it an input, also one that names it by a variable.
                case "function_definition":
                    return StdinRedirect(tree, parent) is { } defined ? (defined, false) : (null, true);
            }
        return (null, scope.RuntimeInput);
    }

    /// <summary>Whether code the command runs reads run-time text when it reads standard input.</summary>
    private static bool HasRuntimeInput(Scope scope)
    {
        var (redirect, runtime) = StandardInput(scope, scope.Command);
        return redirect is { } input ? !IsEmptyInput(scope.Tree, input) : runtime;
    }

    /// <summary>The last redirect of standard input among a node's redirects, which is the one in effect.</summary>
    private static int? StdinRedirect(BashSyntaxTree tree, int node)
    {
        int? last = null;
        foreach (var child in tree.Children(node))
        {
            if (tree.Field(child) != "redirect") continue;
            if (tree.Kind(child) is "herestring_redirect" or "heredoc_redirect"
                || tree.Kind(child) == "file_redirect"
                && (tree.ChildByField(child, "descriptor") is { } descriptor ? tree.Text(descriptor)
                    : DescriptorBefore(tree, tree.StartByte(child))) is null or "0"
                && tree.Children(child).Any(token => !tree.IsNamed(token) && tree.Text(token) is "<" or "<&" or "<&-"))
                last = child;
            // A redirect after a here-document's delimiter is part of the here-document's node.
            if (tree.Kind(child) == "heredoc_redirect" && StdinRedirect(tree, child) is { } after) last = after;
        }
        return last;
    }

    /// <summary>A closed input (<c>&lt;&amp;-</c>) or /dev/null.</summary>
    private static bool IsEmptyInput(BashSyntaxTree tree, int redirect) => tree.Kind(redirect) == "file_redirect"
        && (tree.ChildByField(redirect, "destination") is not { } destination || tree.Text(destination) is "/dev/null" or "-");

    /// <summary>
    /// Reads and analyses a workspace script named by <paramref name="path"/>. After a cd/pushd in
    /// the same text, a relative path is resolved from the root and from every literal directory
    /// the text may have changed to; after a change to a run-time directory it cannot be resolved.
    /// </summary>
    private void InspectScript(Scope scope, ShellWord path, string source, string construct,
        IReadOnlyList<ShellWord>? arguments, bool requireShellInterpreter = false)
    {
        if (path.Resolved is [var resolvedPath]) path = resolvedPath;
        var state = scope.State;
        if (state.Scripts > MaxScripts) return; // Refused for the limit already.
        if (_scripts is not null && path.PathLiteral?.StartsWith('~') == true) state.HomeScript ??= (TextBounds.BoundDiagnostic(source, 300), scope.Origin);
        if (path.PathLiteral is not { } literal || literal.StartsWith('/') || literal.StartsWith('~')
            || state.DirectoryChanges.Count == 0 && !state.ComputedDirectoryChange)
        {
            InspectScriptAt(scope, [path], source, construct, arguments, requireShellInterpreter);
            return;
        }
        if (state.ComputedDirectoryChange)
        {
            Opaque(scope, construct + " after a change to a run-time directory", source,
                $"'{literal}' is run after cd to a directory only known at run time, so which file runs cannot be inspected. Run it by its path from the workspace root.");
            return;
        }
        InspectScriptAt(scope, [path, .. state.DirectoryChanges.Select(directory => ShellWord.FromLiteral("./" + directory + "/" + literal))],
            source, construct, arguments, requireShellInterpreter);
    }

    /// <param name="candidates">The files the path may name (after a cd, one per directory); each that exists is analysed.</param>
    private void InspectScriptAt(Scope scope, IReadOnlyList<ShellWord> candidates, string source, string construct,
        IReadOnlyList<ShellWord>? arguments, bool requireShellInterpreter)
    {
        // A script's $@ is bound when its invocation's words are all known (count and bounds).
        if (arguments is not null && (arguments.Count > MaxPositionalWords || arguments.Any(word => word.UnknownWordCount))) arguments = null;
        var missing = new List<string>();
        foreach (var candidate in candidates)
        {
            if (scope.State.Scripts > MaxScripts) return;
            if (!ScriptExists(scope, candidate, source, construct, arguments, requireShellInterpreter, out var resolved)) missing.Add(resolved);
        }
        // A program run by path that does not exist yet is built or installed by this command (a compiler, npm ci) or
        // fails; a shell's script operand has to exist.
        if (missing.Count == candidates.Count && !requireShellInterpreter)
            Opaque(scope, construct + " not found", source,
                $"'{missing[0]}' does not exist in the workspace yet, so the shell code it would run cannot be inspected (a relative path is resolved from the workspace root and from the directories of literal cd commands). Create the file in one call, then run it in a later call by its path from the workspace root.");
        else foreach (var path in missing) scope.State.ProgramFiles.Add((path, false, WrittenAndRun(scope, path, source, construct)));
    }

    private static ShellOpaqueConstruct WrittenAndRun(Scope scope, string path, string source, string construct) =>
        new(construct + " created by the same command", TextBounds.BoundDiagnostic(source, 300),
            $"'{path}' is written and run in one command, so it cannot be inspected first. Write it in one call and run it in a later call.",
            scope.Origin);

    /// <summary>Analyses one script file. False when it does not exist; anything else that hides it is recorded as opaque.</summary>
    private bool ScriptExists(Scope scope, ShellWord path, string source, string construct,
        IReadOnlyList<ShellWord>? arguments, bool requireShellInterpreter, out string resolved)
    {
        resolved = "";
        // ~+, ~- and ~user name directories known only at run time.
        if (path.PathLiteral is not { } literal || literal.StartsWith('~') && !literal.StartsWith("~/", StringComparison.Ordinal))
        {
            Opaque(scope, construct + " path computed at run time", source,
                $"Name the script by a literal workspace path (for example 'bash scripts/build.sh') so it can be inspected.");
            return true;
        }
        if (ResolveScriptPath(literal, out var outsideKind) is not { } file)
        {
            if (outsideKind == ScriptLocation.WritableTemporary)
                Opaque(scope, construct + " outside the workspace", source,
                    $"'{literal}' is in a temporary directory and cannot be inspected. Save the script inside the workspace and run it from there.");
            else if (outsideKind == ScriptLocation.RuntimeOrAlias)
                // /dev and /proc paths alias runtime input or other locations (/dev/stdin and
                // /dev/fd/N feed a here-document, here-string or pipe; /proc/self/cwd reaches the
                // working directory), so what would run cannot be inspected.
                Opaque(scope, construct + " through a /dev or /proc path", source,
                    $"'{literal}' names a /dev or /proc path, which aliases runtime input or another location and cannot be inspected. Run a literal workspace script instead.");
            else if (path.HasUnquotedGlob) // /*/agent-1/x.sh can match a workspace file.
                Opaque(scope, construct + " path computed at run time", source,
                    $"'{literal}' names whatever file its pattern matches. Name the script by a literal path so it can be inspected.");
            return true; // System files (for example /usr/bin tools) are part of the image, not agent-written code.
        }
        resolved = file;
        if (_scripts is null)
        {
            Opaque(scope, construct + " without a workspace", source,
                "Scripts can only be inspected when the command runs in a workspace.");
            return true;
        }
        var state = scope.State;
        // Another call of a script that uses its parameters runs other commands; a script that runs itself does not get
        // that far (the first call's analysis covers its text).
        var call = arguments is null ? "" : string.Join('\0', arguments.Select(word => word.Literal ?? "$" + word.Source).Prepend(""));
        if (state.MissingScripts.Contains(file)) return false; // After cd, two candidates can be the same file.
        if (state.ScriptsSeen.TryGetValue(file, out var calls))
        {
            if (calls is null || state.ActiveScripts.Contains(file) || !calls.Add(call)) return true;
        }
        else
        {
            state.ScriptsSeen.Add(file, null);
            if (++state.Scripts > MaxScripts)
            {
                Opaque(scope, "script count limit", source, $"More than {MaxScripts} scripts would run. Combine them.");
                return true;
            }
        }
        if (scope.Depth + 1 > MaxDepth)
        {
            Opaque(scope, "nesting limit", source,
                $"Scripts nested more than {MaxDepth} levels deep cannot be analysed. Flatten them.");
            return true;
        }
        var read = _scripts.Read(file, MaxScriptBytes);
        switch (read.Status)
        {
            case ShellScriptReadStatus.NotFound:
                state.MissingScripts.Add(file);
                return false;
            case ShellScriptReadStatus.OutsideRoot:
                if (IsBelow(read.Target!, WritableTemporaryRoots))
                    Opaque(scope, construct + " outside the workspace", source,
                        $"'{file}' links to '{read.Target}' in a temporary directory, which cannot be inspected. Keep scripts inside the workspace.");
                return true;
            case ShellScriptReadStatus.TooLarge when requireShellInterpreter && read.Content is { } prefix && !IsShellScript(prefix):
                return true; // A program run by path that is not shell (a built binary, a Python script) is not analysed.
            case ShellScriptReadStatus.TooLarge:
                Opaque(scope, construct + " too large to inspect", source,
                    $"'{file}' exceeds {MaxScriptBytes / 1024} KiB. Split it into smaller scripts.");
                return true;
            case ShellScriptReadStatus.Unreadable:
                Opaque(scope, construct + " unreadable", source,
                    $"'{file}' could not be read for inspection ({read.Error}). Symbolic links are not followed; run the target file by its own path.");
                return true;
        }
        var content = read.Content!;
        if (requireShellInterpreter && !IsShellScript(content)) return true;
        if (calls is null)
        {
            state.ProgramFiles.Add((file, true, WrittenAndRun(scope, file, source, construct)));
            if (PositionalReference().IsMatch(Encoding.UTF8.GetString(content))) state.ScriptsSeen[file] = new(StringComparer.Ordinal) { call };
        }
        state.ActiveScripts.Add(file);
        AnalyzeSource(content, $"{construct} '{file}'", scope.Depth + 1, state, arguments, HasRuntimeInput(scope));
        state.ActiveScripts.Remove(file);
        return true;
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"\$\{?[#!]?[@*0-9]", System.Text.RegularExpressions.RegexOptions.CultureInvariant)]
    private static partial System.Text.RegularExpressions.Regex PositionalReference();

    private enum ScriptLocation { Workspace, WritableTemporary, System, RuntimeOrAlias }

    private static readonly string[] RuntimeOrAliasRoots = ["/dev", "/proc"];

    private string? ResolveScriptPath(string literal, out ScriptLocation location)
    {
        var path = literal;
        if (path.StartsWith("~/", StringComparison.Ordinal)) path = ".home/" + path[2..];
        location = ScriptLocation.RuntimeOrAlias;
        // Before the dot segments are resolved: what /proc/self/cwd/.. names is not /proc/self.
        if (IsBelow(path, RuntimeOrAliasRoots)) return null;
        // A relative path can leave the root, and either kind can come back to it.
        if (_root is not null) path = NormalizeAbsolute(path.StartsWith('/') ? path : _root.ExecVisibleRoot + "/" + path);
        var relative = !path.StartsWith('/') ? NormalizeRelative(path) : _root is null ? null : WorkspaceRelative(path, _root);
        location = relative is not null ? ScriptLocation.Workspace
            : IsBelow(path, RuntimeOrAliasRoots) ? ScriptLocation.RuntimeOrAlias
            : IsBelow(path, WritableTemporaryRoots) ? ScriptLocation.WritableTemporary : ScriptLocation.System;
        return relative is "." ? null : relative;
    }

    private static bool IsBelow(string path, IEnumerable<string> directories) =>
        directories.Any(directory => path == directory || path.StartsWith(directory + "/", StringComparison.Ordinal));

    private static bool IsShellScript(byte[] content)
    {
        if (content.Length >= 4 && content[0] == 0x7f && content[1] == (byte)'E' && content[2] == (byte)'L' && content[3] == (byte)'F')
            return false;
        if (content.AsSpan(0, Math.Min(content.Length, 4096)).Contains((byte)0)) return false;
        if (content.Length < 2 || content[0] != '#' || content[1] != '!') return true; // bash runs text without a shebang itself.
        var end = Array.IndexOf(content, (byte)'\n');
        var line = Encoding.UTF8.GetString(content, 2, (end < 0 ? content.Length : end) - 2).Trim();
        var words = line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        // The shell can be behind a wrapper and its options: env -S A=1 bash, env -Sbash, env /bin/bash, busybox sh.
        return words.Length == 0 || words
            .Select(word => word.StartsWith("-S", StringComparison.Ordinal) ? word[2..] : word)
            .Any(word => Shells.Contains(word[(word.LastIndexOf('/') + 1)..]));
    }

    /// <summary>Converts an absolute path inside the execution root to a root-relative one.</summary>
    internal static string? WorkspaceRelative(string absolute, ShellPathRoot root)
    {
        foreach (var prefix in new[] { root.ExecVisibleRoot, root.ServerRoot })
        {
            if (prefix is null) continue;
            var trimmed = prefix.TrimEnd('/');
            if (absolute == trimmed) return ".";
            if (absolute.StartsWith(trimmed + "/", StringComparison.Ordinal)) return absolute[(trimmed.Length + 1)..];
        }
        return null;
    }

    /// <summary>Lexically normalizes an absolute path; <c>/..</c> is <c>/</c>.</summary>
    private static string NormalizeAbsolute(string path)
    {
        var parts = new List<string>();
        foreach (var part in path.Split('/'))
        {
            if (part is "" or ".") continue;
            if (part != "..") parts.Add(part);
            else if (parts.Count > 0) parts.RemoveAt(parts.Count - 1);
        }
        return "/" + string.Join('/', parts);
    }

    /// <summary>Lexically normalizes a root-relative path; null when it leaves the root.</summary>
    internal static string? NormalizeRelative(string path)
    {
        var parts = new List<string>();
        foreach (var part in path.Split('/'))
        {
            if (part is "" or ".") continue;
            if (part == "..")
            {
                if (parts.Count == 0) return null;
                parts.RemoveAt(parts.Count - 1);
                continue;
            }
            parts.Add(part);
        }
        return parts.Count == 0 ? "." : string.Join('/', parts);
    }

    // Commands whose non-option operands are files they read or write. Paths are checked
    // lexically against path rules; options that take values are not modelled, so a value
    // can at worst be checked as an extra path.
    private static readonly HashSet<string> ReadOperands = new(StringComparer.Ordinal)
    {
        "cat", "tac", "nl", "head", "tail", "less", "more", "od", "xxd", "hexdump", "strings", "base64", "base32",
        "wc", "sort", "uniq", "cut", "paste", "fold", "fmt", "expand", "unexpand", "diff", "cmp", "comm",
        "md5sum", "sha1sum", "sha224sum", "sha256sum", "sha384sum", "sha512sum", "b2sum", "cksum", "sum", "file",
        "stat", "iconv", "column", "tr"
    };
    private static readonly HashSet<string> PatternThenReadOperands = new(StringComparer.Ordinal)
    {
        "grep", "egrep", "fgrep", "rg", "awk", "gawk", "mawk", "jq", "sed"
    };
    private static readonly HashSet<string> WriteOperands = new(StringComparer.Ordinal)
    {
        "touch", "mkdir", "rmdir", "rm", "shred", "truncate", "tee", "unlink"
    };
    private static readonly HashSet<string> ModeThenWriteOperands = new(StringComparer.Ordinal) { "chmod", "chown", "chgrp" };

    private static void CollectOperandPaths(Scope scope, string command, IReadOnlyList<ShellWord> arguments)
    {
        if (command == "dd")
        {
            foreach (var argument in arguments)
            {
                if (argument.Parts.Count == 0 || argument.Parts[0].Dynamic) continue;
                var head = argument.Parts[0].Text;
                if (head.StartsWith("if=", StringComparison.Ordinal))
                    scope.State.Paths.Add(new(Strip(argument, 3), PathAccess.Read, "dd if=", scope.Origin));
                else if (head.StartsWith("of=", StringComparison.Ordinal))
                    scope.State.Paths.Add(new(Strip(argument, 3), PathAccess.Write, "dd of=", scope.Origin));
            }
            return;
        }
        if (command is "cp" or "install" or "ln" or "mv")
        {
            CollectCopyPaths(scope, command, arguments);
            return;
        }
        var operands = new List<ShellWord>();
        var explicitPattern = false;
        var inPlace = false;
        var optionsEnded = false;
        for (var index = 0; index < arguments.Count; index++)
        {
            var word = arguments[index];
            var literal = word.Literal;
            if (!optionsEnded && literal == "--")
            {
                optionsEnded = true;
                continue;
            }
            if (!optionsEnded && literal is { Length: > 1 } && literal[0] == '-')
            {
                if (literal is "-e" or "-f" or "--regexp" or "--file" or "--expression"
                    || literal.StartsWith("--regexp=", StringComparison.Ordinal) || literal.StartsWith("--file=", StringComparison.Ordinal)
                    || literal.StartsWith("--expression=", StringComparison.Ordinal))
                    explicitPattern = true;
                if (literal is "-e" or "--regexp" or "--expression" && PatternThenReadOperands.Contains(command))
                {
                    index++; // The pattern or script itself.
                    continue;
                }
                if (command == "sed" && (literal == "--in-place" || literal.StartsWith("--in-place=", StringComparison.Ordinal)
                    || !literal.StartsWith("--", StringComparison.Ordinal) && literal.Contains('i')))
                    inPlace = true;
                if (literal is "-f" && command is "grep" or "egrep" or "fgrep" or "rg" or "awk" or "gawk" or "mawk" or "sed"
                    && index + 1 < arguments.Count)
                    scope.State.Paths.Add(new(arguments[++index], PathAccess.Read, $"{command} {literal}", scope.Origin));
                continue;
            }
            operands.Add(word);
        }
        void Add(ShellWord path, PathAccess access) =>
            scope.State.Paths.Add(new(path, access, command, scope.Origin));
        if (ReadOperands.Contains(command))
            foreach (var operand in operands) Add(operand, PathAccess.Read);
        else if (PatternThenReadOperands.Contains(command))
            foreach (var operand in operands.Skip(explicitPattern ? 0 : 1))
                Add(operand, command == "sed" && inPlace ? PathAccess.ReadWrite : PathAccess.Read);
        else if (WriteOperands.Contains(command))
            foreach (var operand in operands) Add(operand, PathAccess.Write);
        else if (ModeThenWriteOperands.Contains(command))
            foreach (var operand in operands.Skip(1)) Add(operand, PathAccess.Write);
    }

    // The last operand, or -t DIRECTORY, is written; the others are read, and mv also removes them.
    private static void CollectCopyPaths(Scope scope, string command, IReadOnlyList<ShellWord> arguments)
    {
        string[] valued = ["-t", "--target-directory", "-S", "--suffix"];
        if (command == "install") valued = [.. valued, "-g", "--group", "-m", "--mode", "-o", "--owner"];
        var target = ReadOptions(arguments, valued, out var sources, permute: true)
            .LastOrDefault(option => option.Name is "-t" or "--target-directory").Value;
        if (target is null)
        {
            if (sources.Length == 0) return;
            target = sources[^1];
            sources = sources[..^1];
        }
        foreach (var file in sources)
        {
            scope.State.Paths.Add(new(file, command == "mv" ? PathAccess.ReadWrite : PathAccess.Read, command, scope.Origin));
            if (target.Literal is { } directory && file.Literal?.TrimEnd('/') is { } from)
                scope.State.PlacedFiles.Add(directory + "/" + from[(from.LastIndexOf('/') + 1)..]);
        }
        scope.State.Paths.Add(new(target, PathAccess.Write, command, scope.Origin));
    }

    private static ShellWord Strip(ShellWord word, int characters)
    {
        var parts = word.Parts.ToList();
        parts[0] = parts[0] with { Text = parts[0].Text[characters..] };
        return new(parts, word.Source[Math.Min(characters, word.Source.Length)..]);
    }

    /// <summary>
    /// Evaluates a word node: quote removal, escapes, and holes for run-time values. With a
    /// resolver, bound positional parameters and (if enabled) statically known variables are
    /// substituted; everything else stays a hole.
    /// </summary>
    internal static ShellWord EvaluateWord(BashSyntaxTree tree, int node, ShellWordResolver? resolver = null)
    {
        var parts = new List<ShellWordPart>();
        AppendWord(tree, node, parts, quoted: false, resolver);
        return new(parts, tree.Text(node));
    }

    /// <summary>Evaluates the word that the nodes form together (<see cref="CommandWords"/>).</summary>
    internal static ShellWord EvaluateWord(BashSyntaxTree tree, int[] nodes, ShellWordResolver? resolver = null)
    {
        if (nodes is [var single]) return EvaluateWord(tree, single, resolver);
        var parts = new List<ShellWordPart>();
        foreach (var node in nodes)
        {
            // After a blank the grammar reads $"…" as a lone $ and a string.
            if (parts is [.., { Text: "$", Quoted: false }] && tree.Source[tree.StartByte(node)] == '"') parts.RemoveAt(parts.Count - 1);
            AppendWord(tree, node, parts, quoted: false, resolver);
        }
        return new(parts, Encoding.UTF8.GetString(tree.Source.AsSpan(tree.StartByte(nodes[0])..tree.EndByte(nodes[^1]))));
    }

    private static void AppendWord(BashSyntaxTree tree, int node, List<ShellWordPart> parts, bool quoted, ShellWordResolver? resolver)
    {
        switch (tree.Kind(node))
        {
            case "command_name" or "concatenation":
                var translated = tree.Children(node).Where(child => tree.Kind(child) is "string").Select(tree.StartByte).ToHashSet();
                foreach (var child in tree.Children(node))
                    // A lone $ is itself, except in front of a string: $"…" is that string.
                    if (tree.IsNamed(child) || tree.Kind(child) == "$" && !translated.Contains(tree.EndByte(child)))
                        AppendWord(tree, child, parts, quoted, resolver);
                return;
            case "$" or "==" or "=~":
                parts.Add(new(tree.Text(node), quoted, false));
                return;
            case "word" or "number" or "extglob_pattern" or "special_variable_name" or "variable_name" or "regex"
                or "test_operator" or "file_descriptor":
                if (quoted) parts.Add(new(tree.Text(node), true, false));
                else AppendUnquoted(tree.Text(node), parts);
                return;
            case "variable_assignment":
                {
                    var name = tree.ChildByField(node, "name");
                    var value = tree.ChildByField(node, "value");
                    parts.Add(new((name is null ? "" : tree.Text(name.Value)) + "=", true, false));
                    if (value is not null) AppendWord(tree, value.Value, parts, quoted, resolver);
                    return;
                }
            case "raw_string":
                {
                    var text = tree.Text(node);
                    parts.Add(new(text.Length >= 2 ? text[1..^1] : "", true, false));
                    return;
                }
            case "ansi_c_string":
                {
                    var text = tree.Text(node);
                    parts.Add(new(text.Length >= 3 ? DecodeAnsiC(text[2..^1]) : "", true, false));
                    return;
                }
            case "string" or "translated_string":
                {
                    var any = false;
                    foreach (var child in tree.Children(node))
                    {
                        if (!tree.IsNamed(child)) continue;
                        any = true;
                        if (tree.Kind(child) == "string_content")
                            parts.Add(new(UnescapeDoubleQuoted(tree.Text(child)), true, false));
                        else AppendWord(tree, child, parts, quoted: true, resolver);
                    }
                    if (!any) parts.Add(new("", true, false));
                    return;
                }
            case "simple_expansion" or "expansion" when resolver is not null && ExpandedName(tree, node) is { } expanded
                                                       && Substitute(node, expanded, quoted, resolver) is { } value:
                {
                    var leading = tree.Text(node).IndexOf('$');
                    if (leading > 0) parts.Add(new(tree.Text(node)[..leading], true, false));
                    parts.AddRange(value);
                    return;
                }
            default:
                // simple_expansion, expansion, command_substitution, process_substitution,
                // arithmetic_expansion, brace_expression and anything else run-time.
                parts.Add(new("", quoted, true));
                return;
        }
    }

    /// <summary>The parameter a plain <c>$name</c>/<c>${name}</c> expands (no operators), or null.</summary>
    internal static (string Name, bool Special)? ExpandedName(BashSyntaxTree tree, int node)
    {
        int? parameter = null;
        foreach (var child in tree.Children(node))
        {
            if (tree.IsNamed(child))
            {
                if (parameter is not null || tree.Kind(child) is not ("variable_name" or "special_variable_name")) return null;
                parameter = child;
            }
            // tree-sitter-bash 0.25.1 attaches whitespace before "$" inside strings to the token.
            else if (tree.Text(child).TrimStart() is not ("$" or "${" or "}")) return null;
        }
        return parameter is { } value ? (tree.Text(value), tree.Kind(value) == "special_variable_name") : null;
    }

    // What makes an unquoted value a pattern for file names; the parenthesis is that of extglob, as in @(a|b), and
    // bash 5.0 also reads a backslash so.
    private const string PatternCharacters = "*?[(\\";

    private static IEnumerable<ShellWordPart>? Substitute(int node, (string Name, bool Special) parameter,
        bool quoted, ShellWordResolver resolver)
    {
        ShellWord? value;
        if (resolver.Bindings.Budget.Exhausted) return null;
        if (parameter.Special || parameter.Name.All(char.IsAsciiDigit))
        {
            if (resolver.PositionalAt(node) is not { } positional) return null;
            value = parameter.Name switch
            {
                "#" => ShellWord.FromLiteral(positional.Count.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                "@" when positional.Count > 1 => null, // Several words inside a larger word.
                "@" or "*" => positional.Count == 0 ? ShellWord.FromLiteral("")
                    : positional.All(word => word.IsLiteral && !word.HasUnquotedGlob) ? ShellWord.FromLiteral(string.Join(' ', positional.Select(word => word.Literal)))
                    : positional.Count == 1 ? positional[0] : null,
                _ when !parameter.Special && int.TryParse(parameter.Name, out var index) && index >= 1 =>
                    index <= positional.Count ? positional[index - 1] : ShellWord.FromLiteral(""),
                _ => null
            };
            if (value?.HasUnquotedGlob == true) return null; // The call passes the file it matches.
        }
        else value = resolver.Variable(parameter.Name, node);
        if (value is null || value.UnknownWordCount || !resolver.Bindings.Budget.Spend(value.Parts.Sum(part => part.Text.Length + 1L))) return null;
        // Unquoted values are split and globbed by the shell: only plain literal text is substituted.
        if (!quoted && value.Parts.Any(part => part.Text.AsSpan().IndexOfAny(" \t\n") >= 0)) return [ShellWordPart.Split];
        if (!quoted && (resolver.Bindings.FieldSeparatorChanged || !value.IsLiteral
            || value.Literal!.AsSpan().IndexOfAny(PatternCharacters) >= 0)) return null;
        return value.Parts.Select(part => part with { Quoted = true });
    }

    /// <summary>Unquoted text: a backslash quotes the next character; backslash-newline is removed.</summary>
    private static void AppendUnquoted(string text, List<ShellWordPart> parts)
    {
        var run = new StringBuilder(text.Length);
        for (var index = 0; index < text.Length; index++)
        {
            if (text[index] != '\\' || index + 1 >= text.Length)
            {
                run.Append(text[index]);
                continue;
            }
            index++;
            if (text[index] == '\n') continue;
            if (run.Length > 0) parts.Add(new(run.ToString(), false, false));
            run.Clear();
            parts.Add(new(text[index].ToString(), true, false));
        }
        if (run.Length > 0 || parts.Count == 0) parts.Add(new(run.ToString(), false, false));
    }

    private static string UnescapeDoubleQuoted(string text)
    {
        if (!text.Contains('\\')) return text;
        var builder = new StringBuilder(text.Length);
        for (var index = 0; index < text.Length; index++)
        {
            if (text[index] == '\\' && index + 1 < text.Length && text[index + 1] is '$' or '`' or '"' or '\\' or '\n')
            {
                index++;
                if (text[index] != '\n') builder.Append(text[index]);
            }
            else builder.Append(text[index]);
        }
        return builder.ToString();
    }

    /// <summary>
    /// $'…' as bash reads it: <c>\nnn</c> and <c>\x</c> each name one byte of UTF-8 text (<c>\547</c> is
    /// <c>g</c>), and an escape for NUL ends the string.
    /// </summary>
    private static string DecodeAnsiC(string text)
    {
        var bytes = new List<byte>(text.Length);
        for (var index = 0; index < text.Length; index++)
        {
            var escape = text.IndexOf('\\', index);
            if (escape < 0 || escape + 1 >= text.Length)
            {
                Append(text[index..]);
                break;
            }
            Append(text[index..escape]);
            index = escape + 1;
            var next = text[index];
            var start = bytes.Count;
            switch (next)
            {
                case 'n': bytes.Add((byte)'\n'); break;
                case 't': bytes.Add((byte)'\t'); break;
                case 'r': bytes.Add((byte)'\r'); break;
                case 'a': bytes.Add((byte)'\a'); break;
                case 'b': bytes.Add((byte)'\b'); break;
                case 'e' or 'E': bytes.Add(0x1b); break;
                case 'f': bytes.Add((byte)'\f'); break;
                case 'v': bytes.Add((byte)'\v'); break;
                case 'x':
                    {
                        // \x{…} takes any number of digits; the closing brace may be missing.
                        var braced = index + 1 < text.Length && text[index + 1] == '{';
                        if (braced) index++;
                        var value = Digits(16, braced ? int.MaxValue : 2, out var digits);
                        if (braced && index + 1 < text.Length && text[index + 1] == '}') index++;
                        if (digits == 0 && !braced) Append("\\x");
                        else bytes.Add((byte)value);
                        break;
                    }
                case >= '0' and <= '7':
                    index--;
                    bytes.Add((byte)Digits(8, 3, out _));
                    break;
                case 'u' or 'U':
                    {
                        var value = Digits(16, next == 'u' ? 4 : 8, out var digits);
                        // An invalid scalar value stays as the escape so a spelled-out name does not falsely match.
                        Append(digits == 0 || !Rune.IsValid(value) ? "\\" + next : new Rune(value).ToString());
                        break;
                    }
                case 'c':
                    // \cX is the control character for X (\c? is DEL, \c\\ takes both backslashes). A lone trailing \c stays.
                    if (index + 1 < text.Length)
                    {
                        var control = text[++index];
                        if (control == '\\' && index + 1 < text.Length && text[index + 1] == '\\') index++;
                        bytes.Add((byte)(control == '?' ? 0x7f : char.ToUpperInvariant(control) & 0x1f));
                    }
                    else Append("\\c");
                    break;
                default:
                    Append(next is '\\' or '\'' or '"' or '?' ? next.ToString() : "\\" + next);
                    break;
            }
            if (bytes.Count > start && bytes[start] == 0)
            {
                bytes.RemoveRange(start, bytes.Count - start);
                break;
            }

            // The value of the digits after index, which it moves to the last of them; the low 32 bits are kept.
            uint Digits(uint radix, int most, out int count)
            {
                var value = 0u;
                for (count = 0; count < most && index + 1 < text.Length && char.IsAsciiHexDigit(text[index + 1])
                    && Convert.ToUInt32(text[index + 1].ToString(), 16) is var digit && digit < radix; count++, index++)
                    value = unchecked(value * radix + digit);
                return value;
            }
        }
        return Encoding.UTF8.GetString([.. bytes]);

        void Append(string literal) => bytes.AddRange(Encoding.UTF8.GetBytes(literal));
    }
}
