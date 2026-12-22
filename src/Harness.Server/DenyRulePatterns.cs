using System.Text;

/// <summary>How a rule pattern relates to a subject.</summary>
internal enum PatternMatch
{
    None = 0,
    /// <summary>A run-time value or unexpanded glob in the subject could make it match.</summary>
    Possible = 1,
    Definite = 2,
}

[Flags]
internal enum PathAccess
{
    Read = 1,
    Write = 2,
    ReadWrite = Read | Write,
}

/// <summary>One character position of a compiled glob.</summary>
internal readonly record struct GlobElement(GlobElementKind Kind, char Char = '\0', string? Class = null, bool Negated = false)
{
    internal bool MatchesChar(char value) => Kind switch
    {
        GlobElementKind.Char => value == Char,
        GlobElementKind.One => value != '/',
        GlobElementKind.Class => value != '/' && ClassContains(value) != Negated,
        _ => false
    };

    /// <summary>Whether some character other than <c>/</c> (and, optionally, <c>.</c>) matches.</summary>
    internal bool MatchesSomeChar(bool excludeDot) => Kind switch
    {
        GlobElementKind.Char => Char != '/' && !(excludeDot && Char == '.'),
        GlobElementKind.One => true,
        GlobElementKind.Class => Negated || Class!.Any(value => value != '/' && !(excludeDot && value == '.')),
        _ => false
    };

    private bool ClassContains(char value)
    {
        var members = Class!;
        for (var index = 0; index < members.Length; index++)
        {
            if (index + 2 < members.Length && members[index + 1] == '-')
            {
                if (value >= members[index] && value <= members[index + 2]) return true;
                index += 2;
            }
            else if (members[index] == value) return true;
        }
        return false;
    }
}

internal enum GlobElementKind
{
    Char,
    One,
    Class,
    /// <summary>Any characters within one path component (shell tokens: any characters).</summary>
    AnySegment,
    /// <summary>Any characters including <c>/</c>.</summary>
    AnyPath,
}

/// <summary>Shared glob compilation and matching against <see cref="WordElement"/> subjects.</summary>
internal static class GlobMatcher
{
    private const int MaxStates = 200_000;

    /// <summary>
    /// Parses <c>*</c>, <c>?</c>, <c>[...]</c> (with <c>!</c>/<c>^</c> negation and ranges) and
    /// backslash escapes. Returns null with an error for an unterminated class or trailing escape.
    /// </summary>
    internal static List<GlobElement>? Compile(string text, bool pathSegments, out string? error)
    {
        error = null;
        var elements = new List<GlobElement>();
        for (var index = 0; index < text.Length; index++)
        {
            var character = text[index];
            switch (character)
            {
                case '\\':
                    if (index + 1 >= text.Length)
                    {
                        error = "ends with an unpaired backslash";
                        return null;
                    }
                    elements.Add(new(GlobElementKind.Char, text[++index]));
                    break;
                case '*':
                    elements.Add(new(pathSegments ? GlobElementKind.AnySegment : GlobElementKind.AnyPath));
                    while (index + 1 < text.Length && text[index + 1] == '*') index++;
                    break;
                case '?':
                    elements.Add(new(GlobElementKind.One));
                    break;
                case '[':
                    {
                        var cursor = index + 1;
                        var negated = cursor < text.Length && text[cursor] is '!' or '^';
                        if (negated) cursor++;
                        var members = new StringBuilder();
                        if (cursor < text.Length && text[cursor] == ']') members.Append(text[cursor++]);
                        while (cursor < text.Length && text[cursor] != ']')
                        {
                            if (text[cursor] == '\\' && cursor + 1 < text.Length) cursor++;
                            members.Append(text[cursor++]);
                        }
                        if (cursor >= text.Length || members.Length == 0)
                        {
                            error = "has an unterminated or empty [...] class";
                            return null;
                        }
                        elements.Add(new(GlobElementKind.Class, Class: members.ToString(), Negated: negated));
                        index = cursor;
                        break;
                    }
                default:
                    elements.Add(new(GlobElementKind.Char, character));
                    break;
            }
        }
        return elements;
    }

    /// <summary>
    /// Matches a glob against a subject. By default holes are unknown values that only
    /// wildcards absorb, so a match holds whatever they contain. With
    /// <paramref name="holesMayBeAnyText"/> a hole may also produce the characters the
    /// pattern needs; with <paramref name="globsMayExpand"/> unexpanded subject globs may
    /// produce any matching file name. Either makes the result "some value could match".
    /// </summary>
    internal static bool Match(IReadOnlyList<GlobElement> pattern, IReadOnlyList<WordElement> subject,
        bool holesMayBeAnyText = false, bool globsMayExpand = false) =>
        Search(pattern, subject, holesMayBeAnyText, globsMayExpand) != PatternMatch.None;

    /// <summary>
    /// A match that holds whatever the holes contain. <see cref="PatternMatch.Possible"/> means the search was given
    /// up: a deny rule then denies the unexamined text and an allow rule does not lift a deny for it.
    /// </summary>
    internal static PatternMatch MatchAsWritten(IReadOnlyList<GlobElement> pattern, IReadOnlyList<WordElement> subject) =>
        Search(pattern, subject, holesMayBeAnyText: false, globsMayExpand: false);

    private static PatternMatch Search(IReadOnlyList<GlobElement> pattern, IReadOnlyList<WordElement> subject,
        bool holesMayBeAnyText, bool globsMayExpand)
    {
        // States are (pattern index, subject index, glob-in-progress emitted a character).
        var visited = new HashSet<(int, int, bool)>();
        var stack = new Stack<(int Pattern, int Subject, bool Emitted)>();
        stack.Push((0, 0, false));
        while (stack.Count > 0)
        {
            var (i, j, emitted) = stack.Pop();
            if (!visited.Add((i, j, emitted))) continue;
            // Bounded: patterns and subjects are normally short.
            if (visited.Count > MaxStates) return PatternMatch.Possible;
            if (i == pattern.Count && j == subject.Count) return PatternMatch.Definite;
            var p = i < pattern.Count ? pattern[i] : default;
            var hasP = i < pattern.Count;
            var w = j < subject.Count ? subject[j] : default;
            var hasW = j < subject.Count;
            if (hasP && p.Kind is GlobElementKind.AnySegment or GlobElementKind.AnyPath)
            {
                stack.Push((i + 1, j, false));
                if (hasW && (p.Kind == GlobElementKind.AnyPath || w.Kind != WordElementKind.Char || w.Char != '/'))
                    stack.Push((i, j + 1, false));
                continue;
            }
            if (!hasW) continue;
            switch (w.Kind)
            {
                case WordElementKind.Char:
                    if (hasP && p.MatchesChar(w.Char)) stack.Push((i + 1, j + 1, false));
                    break;
                case WordElementKind.Hole:
                    if (!holesMayBeAnyText) break;
                    stack.Push((i, j + 1, false));
                    if (hasP) stack.Push((i + 1, j, true));
                    break;
                case WordElementKind.GlobAny:
                    if (!globsMayExpand) break;
                    stack.Push((i, j + 1, false));
                    if (hasP && p.MatchesSomeChar(excludeDot: w.ComponentStart && !emitted))
                        stack.Push((i + 1, j, true));
                    break;
                case WordElementKind.GlobOne:
                    if (globsMayExpand && hasP && p.MatchesSomeChar(excludeDot: w.ComponentStart))
                        stack.Push((i + 1, j + 1, false));
                    break;
            }
        }
        return PatternMatch.None;
    }
}

/// <summary>
/// A shell command pattern: whitespace-separated tokens matched against an analysed
/// command's argv (quoting removed, globs and braces not expanded). A token that is a
/// lone <c>*</c> matches any number of words, including none; inside a token <c>*</c>
/// matches any characters, <c>?</c> one character, <c>[...]</c> a class and
/// <c>{a,b}</c> one of the listed alternatives. A backslash makes the next character
/// literal (<c>\*</c> is a literal star, <c>\ </c> a space). The first token also
/// matches the basename of a command run by path.
/// </summary>
internal sealed class ShellCommandPattern
{
    internal const int MaxTokens = 64;
    private const int MaxVariants = 64;

    private readonly Token[] _tokens;
    private readonly int _prefixLength;

    private sealed record Token(bool Words, IReadOnlyList<IReadOnlyList<GlobElement>> Variants, bool Literal, bool HasSlash);

    private ShellCommandPattern(string text, Token[] tokens)
    {
        Text = text;
        _tokens = tokens;
        _prefixLength = tokens.TakeWhile(token => token.Literal).Count();
    }

    internal string Text { get; }

    internal static ShellCommandPattern? TryParse(string text, out string? error)
    {
        error = null;
        var raw = SplitTokens(text, out error);
        if (raw is null) return null;
        if (raw.Count == 0)
        {
            error = "Shell patterns need at least one token, for example 'git push *'.";
            return null;
        }
        if (raw.Count > MaxTokens)
        {
            error = $"Shell patterns may have at most {MaxTokens} tokens.";
            return null;
        }
        var tokens = new List<Token>();
        foreach (var token in raw)
        {
            if (token == "*")
            {
                tokens.Add(new(true, [], false, false));
                continue;
            }
            var variants = ExpandAlternatives(token, out error);
            if (variants is null)
            {
                error = $"Token '{token}' {error}.";
                return null;
            }
            var compiled = new List<IReadOnlyList<GlobElement>>();
            foreach (var variant in variants)
            {
                var elements = GlobMatcher.Compile(variant, pathSegments: false, out error);
                if (elements is null)
                {
                    error = $"Token '{token}' {error}.";
                    return null;
                }
                compiled.Add(elements);
            }
            var literal = variants.Count == 1 && compiled[0].All(element => element.Kind == GlobElementKind.Char);
            tokens.Add(new(false, compiled, literal, compiled.Any(variant => variant.Any(element => element is { Kind: GlobElementKind.Char, Char: '/' }))));
        }
        return new(text, tokens.ToArray());
    }

    private static List<string>? SplitTokens(string text, out string? error)
    {
        error = null;
        var tokens = new List<string>();
        var current = new StringBuilder();
        for (var index = 0; index < text.Length; index++)
        {
            var character = text[index];
            if (character == '\\' && index + 1 < text.Length)
            {
                current.Append(character).Append(text[++index]);
                continue;
            }
            if (char.IsWhiteSpace(character))
            {
                if (current.Length > 0) tokens.Add(current.ToString());
                current.Clear();
                continue;
            }
            current.Append(character);
        }
        if (current.Length > 0) tokens.Add(current.ToString());
        return tokens;
    }

    /// <summary>Expands <c>{a,b}</c> lists (not nested) into the token's alternatives.</summary>
    private static List<string>? ExpandAlternatives(string token, out string? error)
    {
        error = null;
        var variants = new List<string> { "" };
        for (var index = 0; index < token.Length; index++)
        {
            var character = token[index];
            if (character == '\\' && index + 1 < token.Length)
            {
                for (var variant = 0; variant < variants.Count; variant++) variants[variant] += token.Substring(index, 2);
                index++;
                continue;
            }
            if (character == '}')
            {
                error = "has an unmatched '}' (escape it as \\})";
                return null;
            }
            if (character != '{')
            {
                for (var variant = 0; variant < variants.Count; variant++) variants[variant] += character;
                continue;
            }
            var options = new List<string>();
            var option = new StringBuilder();
            var cursor = index + 1;
            for (; cursor < token.Length && token[cursor] != '}'; cursor++)
            {
                if (token[cursor] == '\\' && cursor + 1 < token.Length)
                {
                    option.Append(token, cursor, 2);
                    cursor++;
                }
                else if (token[cursor] == '{')
                {
                    error = "nests '{...}' lists, which are not supported";
                    return null;
                }
                else if (token[cursor] == ',')
                {
                    options.Add(option.ToString());
                    option.Clear();
                }
                else option.Append(token[cursor]);
            }
            if (cursor >= token.Length)
            {
                error = "has an unterminated '{' list";
                return null;
            }
            options.Add(option.ToString());
            if (options.Count < 2)
            {
                error = "has a '{...}' list without a comma (escape literal braces as \\{ and \\})";
                return null;
            }
            var expanded = new List<string>();
            foreach (var prefix in variants)
                foreach (var value in options)
                    expanded.Add(prefix + value);
            if (expanded.Count > MaxVariants)
            {
                error = $"expands to more than {MaxVariants} alternatives";
                return null;
            }
            variants = expanded;
            index = cursor;
        }
        return variants;
    }

    internal PatternMatch Match(IReadOnlyList<ShellWord> argv)
    {
        var words = argv.Select(word => word.CommandElements()).ToArray();
        // best[j]: the strongest result for matching the tokens seen so far to words[0..j).
        var best = new PatternMatch[words.Length + 1];
        var reachable = new bool[words.Length + 1];
        reachable[0] = true;
        best[0] = PatternMatch.Definite;
        for (var tokenIndex = 0; tokenIndex < _tokens.Length; tokenIndex++)
        {
            var token = _tokens[tokenIndex];
            var nextBest = new PatternMatch[words.Length + 1];
            var nextReachable = new bool[words.Length + 1];
            if (token.Words)
            {
                var running = PatternMatch.None;
                var any = false;
                for (var j = 0; j <= words.Length; j++)
                {
                    if (reachable[j])
                    {
                        running = any ? Max(running, best[j]) : best[j];
                        any = true;
                    }
                    if (!any) continue;
                    nextBest[j] = running;
                    nextReachable[j] = true;
                }
            }
            else
            {
                for (var j = 0; j < words.Length; j++)
                {
                    if (!reachable[j]) continue;
                    var result = Compare(token, tokenIndex, words[j]);
                    if (result == PatternMatch.None) continue;
                    var combined = Min(best[j], result);
                    if (!nextReachable[j + 1] || combined > nextBest[j + 1]) nextBest[j + 1] = combined;
                    nextReachable[j + 1] = true;
                }
            }
            best = nextBest;
            reachable = nextReachable;
        }
        return reachable[words.Length] ? best[words.Length] : PatternMatch.None;
    }

    private PatternMatch Compare(Token token, int tokenIndex, WordElement[] word)
    {
        var candidates = new List<WordElement[]> { word };
        if (tokenIndex == 0 && !token.HasSlash)
        {
            var slash = Array.FindLastIndex(word, element => element is { Kind: WordElementKind.Char, Char: '/' });
            if (slash >= 0) candidates.Add(word[(slash + 1)..]);
        }
        var written = PatternMatch.None;
        foreach (var candidate in candidates)
            foreach (var variant in token.Variants)
                written = Max(written, GlobMatcher.MatchAsWritten(variant, candidate));
        if (written != PatternMatch.None) return written;
        // A run-time value in the command name or the command-prefix part (for example
        // '"$dir/git"' or 'git $subcommand') could select a denied command family.
        if ((tokenIndex == 0 || tokenIndex < _prefixLength) && word.Any(element => element.Kind == WordElementKind.Hole))
            foreach (var candidate in candidates)
                foreach (var variant in token.Variants)
                    if (GlobMatcher.Match(variant, candidate, holesMayBeAnyText: true)) return PatternMatch.Possible;
        return PatternMatch.None;
    }

    private static PatternMatch Max(PatternMatch left, PatternMatch right) => left > right ? left : right;
    private static PatternMatch Min(PatternMatch left, PatternMatch right) => left < right ? left : right;
}

/// <summary>
/// A path pattern with gitignore-style globs, matched against root-relative paths:
/// a pattern without a slash (other than a trailing one) matches at any depth; a leading
/// or inner slash anchors it to the root; <c>*</c>, <c>?</c> and <c>[...]</c> stay within
/// one path component; a leading <c>**/</c>, an inner <c>/**/</c> and a trailing <c>/**</c>
/// span directories. A path matches when it or any of its parent directories matches, so
/// <c>.git</c> covers everything inside <c>.git/</c>. A trailing slash is accepted but does
/// not distinguish files from directories. <c>!</c> negation is not supported; use an
/// allow rule instead.
/// </summary>
internal sealed class PathRulePattern
{
    private const int MaxDoubleStars = 4;
    private readonly IReadOnlyList<IReadOnlyList<GlobElement>> _variants;

    private PathRulePattern(string text, IReadOnlyList<IReadOnlyList<GlobElement>> variants)
    {
        Text = text;
        _variants = variants;
    }

    internal string Text { get; }

    internal static PathRulePattern? TryParse(string text, out string? error)
    {
        error = null;
        if (text.StartsWith('!'))
        {
            error = "Path patterns cannot start with '!'; add an allow rule after the deny rule instead.";
            return null;
        }
        var body = text;
        while (body.Length > 1 && body.EndsWith('/') && !body.EndsWith("\\/", StringComparison.Ordinal)) body = body[..^1];
        var anchored = body.StartsWith('/');
        if (anchored) body = body[1..];
        if (body.Length == 0 || body == "**")
        {
            error = body.Length == 0
                ? "Path patterns need a name, for example '.env*' or 'secrets/**'."
                : "A '**' path pattern would match every path; use 'tool' or 'shell' rules to deny tools instead.";
            return null;
        }
        var segments = body.Split('/');
        if (segments.Any(segment => segment is "" or "." or ".."))
        {
            error = "Path patterns cannot contain empty, '.' or '..' components.";
            return null;
        }
        anchored |= segments.Length > 1;
        if (segments.Count(segment => segment == "**") > MaxDoubleStars)
        {
            error = $"Path patterns may contain at most {MaxDoubleStars} '**' components.";
            return null;
        }
        // Each '**' component either spans zero directories or one or more; expand both.
        var variants = new List<List<GlobElement>> { new() };
        var leadingDirectories = !anchored;
        for (var index = 0; index < segments.Length; index++)
        {
            var segment = segments[index];
            if (segment == "**")
            {
                if (index == segments.Length - 1)
                {
                    // Trailing '/**': everything inside the preceding directory.
                    foreach (var variant in variants)
                    {
                        variant.Add(new(GlobElementKind.Char, '/'));
                        variant.Add(new(GlobElementKind.AnyPath));
                    }
                    continue;
                }
                var expanded = new List<List<GlobElement>>();
                foreach (var variant in variants)
                {
                    var separator = variant.Count > 0;
                    expanded.Add([.. variant, .. separator ? [new GlobElement(GlobElementKind.Char, '/')] : Array.Empty<GlobElement>()]);
                    expanded.Add([.. variant, .. separator ? [new GlobElement(GlobElementKind.Char, '/')] : Array.Empty<GlobElement>(),
                        new(GlobElementKind.AnyPath), new(GlobElementKind.Char, '/')]);
                }
                variants = expanded;
                // The next segment follows the separator already added.
                var compiledNext = GlobMatcher.Compile(segments[++index], pathSegments: true, out error);
                if (compiledNext is null || segments[index] == "**")
                {
                    error = compiledNext is null ? $"Path pattern {error}." : "Path patterns cannot repeat '**/**'.";
                    return null;
                }
                foreach (var variant in variants) variant.AddRange(compiledNext);
                continue;
            }
            var compiled = GlobMatcher.Compile(segment, pathSegments: true, out error);
            if (compiled is null)
            {
                error = $"Path pattern {error}.";
                return null;
            }
            foreach (var variant in variants)
            {
                if (variant.Count > 0) variant.Add(new(GlobElementKind.Char, '/'));
                variant.AddRange(compiled);
            }
        }
        var final = new List<IReadOnlyList<GlobElement>>();
        foreach (var variant in variants)
        {
            // Unanchored patterns match below any directory; every pattern covers descendants.
            var prefixes = leadingDirectories
                ? new[] { Array.Empty<GlobElement>(), new[] { new GlobElement(GlobElementKind.AnyPath), new GlobElement(GlobElementKind.Char, '/') } }
                : [Array.Empty<GlobElement>()];
            foreach (var prefix in prefixes)
            {
                final.Add([.. prefix, .. variant]);
                final.Add([.. prefix, .. variant, new GlobElement(GlobElementKind.Char, '/'), new GlobElement(GlobElementKind.AnyPath)]);
            }
        }
        return new(text, final);
    }

    /// <summary>Matches a normalized root-relative path (no leading slash, '.' for the root).</summary>
    internal PatternMatch Match(string relativePath) =>
        Match(relativePath.Select(character => new WordElement(WordElementKind.Char, character)).ToArray());

    /// <summary>
    /// Matches path elements from a shell word: run-time values are unknown text that only
    /// wildcards absorb; unexpanded globs make the result at most <see cref="PatternMatch.Possible"/>.
    /// </summary>
    internal PatternMatch Match(IReadOnlyList<WordElement> path)
    {
        var globbed = path.Any(element => element.Kind is WordElementKind.GlobAny or WordElementKind.GlobOne);
        var holed = path.Any(element => element.Kind == WordElementKind.Hole);
        // A definite match needs no help from holes or globs (holes are only absorbed by the
        // pattern's own wildcards here); the literal parts alone decide it.
        var written = PatternMatch.None;
        if (!globbed)
            foreach (var variant in _variants)
                if (GlobMatcher.MatchAsWritten(variant, path) is var result && result > written) written = result;
        if (written != PatternMatch.None) return written;
        // Otherwise a run-time value ('cat "$f"') or an unexpanded glob could name a denied path, so
        // an unknown operand is a possible match of a path deny rule, like an unknown command name.
        if (globbed || holed)
            foreach (var variant in _variants)
                if (GlobMatcher.Match(variant, path, holesMayBeAnyText: holed, globsMayExpand: globbed))
                    return PatternMatch.Possible;
        return PatternMatch.None;
    }
}
