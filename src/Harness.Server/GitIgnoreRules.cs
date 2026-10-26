
// The .gitignore subset honoured by file_search (and file_read's did-you-mean scan).
// docs/execution.md is the contract; this follows gitignore(5) for that subset:
//   * one file per directory, read when the directory is scanned; its patterns are
//     relative to that directory, deeper files override shallower ones, and within a
//     file the last matching pattern wins;
//   * blank lines and '#' comments are skipped; a UTF-8 BOM and a CR before LF are
//     ignored; trailing spaces are trimmed unless escaped with '\';
//   * '!' negates, '\!' and '\#' are literal, '\' escapes the next character;
//   * a trailing '/' matches directories only; a '/' at the start or in the middle
//     anchors the pattern to its directory, otherwise it matches a name at any depth;
//   * '*' and '?' never match '/', '[...]' classes (ranges, '!' or '^' negation, POSIX
//     [:name:] classes) never match '/' (an unescaped '/' always separates segments), and
//     "**" is special only as "**/", "/**/", a trailing "/**" or the whole pattern; other
//     runs are one '*'; a pattern ending in an unescaped '\' is invalid and never matches;
//   * matching is case-sensitive (core.ignorecase=false).
// At most MaxApplicablePatterns patterns apply to one path (its directory chain's files);
// a file that would exceed that is not applied, like an oversized one.
// Not read: .git/info/exclude, core.excludesFile, global git configuration, .ignore or
// .rgignore files, and .gitignore files that are symbolic links (git does not follow
// them either). A directory excluded by a pattern is never entered, so as in git a
// negation cannot re-include a path beneath it.
internal sealed class GitIgnoreRules
{
    internal const string FileName = ".gitignore";
    internal const int MaxFileBytes = 256 * 1_024;
    internal const int MaxApplicablePatterns = 4_096;

    private static readonly System.Text.UTF8Encoding StrictUtf8 = new(false, true);
    private readonly Pattern[] _patterns;

    private GitIgnoreRules(string baseDirectory, Pattern[] patterns)
    {
        BaseDirectory = baseDirectory;
        _patterns = patterns;
    }

    // Workspace-relative directory holding the file, "" for the workspace root.
    internal string BaseDirectory { get; }
    internal int PatternCount => _patterns.Length;

    internal static GitIgnoreRules Parse(string content, string baseDirectory)
    {
        var patterns = new List<Pattern>();
        var text = content.StartsWith('﻿') ? content[1..] : content;
        foreach (var rawLine in text.Split('\n'))
        {
            var line = rawLine.EndsWith('\r') ? rawLine[..^1] : rawLine;
            if (TryParsePattern(line) is { } pattern) patterns.Add(pattern);
        }
        return new GitIgnoreRules(baseDirectory, patterns.ToArray());
    }

    // One directory's file ("." for the workspace root) through the confined workspace reader,
    // which refuses symbolic links. Null when it is absent, unreadable, larger than
    // min(MaxFileBytes, maximumBytes) or not UTF-8: it then contributes no rules.
    // bytesRead counts what was read, including a file that failed to decode.
    internal static GitIgnoreRules? TryLoad(string workspace, string directory, long maximumBytes, out int bytesRead)
    {
        bytesRead = 0;
        var baseDirectory = directory == "." ? "" : directory;
        try
        {
            using var stream = WorkspaceFileSystem.OpenFileForRead(
                baseDirectory.Length == 0 ? FileName : $"{baseDirectory}/{FileName}", workspace);
            if (stream.Length > Math.Min(MaxFileBytes, maximumBytes)) return null;
            var buffer = new byte[stream.Length];
            stream.ReadExactly(buffer);
            bytesRead = buffer.Length;
            return Parse(StrictUtf8.GetString(buffer), baseDirectory);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
                                              or System.Text.DecoderFallbackException)
        {
            return null;
        }
    }

    // Null when no pattern of this file decides; true when ignored, false when re-included.
    internal bool? Decide(string workspaceRelativePath, bool isDirectory)
    {
        if (_patterns.Length == 0) return null;
        string relative;
        if (BaseDirectory.Length == 0) relative = workspaceRelativePath;
        else if (workspaceRelativePath.Length > BaseDirectory.Length
                 && workspaceRelativePath.StartsWith(BaseDirectory, StringComparison.Ordinal)
                 && workspaceRelativePath[BaseDirectory.Length] == '/')
            relative = workspaceRelativePath[(BaseDirectory.Length + 1)..];
        else return null;
        var slash = relative.LastIndexOf('/');
        var name = slash < 0 ? relative : relative[(slash + 1)..];
        string[]? segments = null;
        for (var index = _patterns.Length - 1; index >= 0; index--)
        {
            var pattern = _patterns[index];
            if (pattern.DirectoryOnly && !isDirectory) continue;
            var matched = pattern.Anchored
                ? pattern.MatchesPath(relative, segments ??= relative.Split('/'))
                : pattern.MatchesName(name);
            if (matched) return !pattern.Negated;
        }
        return null;
    }

    private static Pattern? TryParsePattern(string line)
    {
        if (line.Length == 0 || line[0] == '#') return null;
        line = TrimUnescapedTrailingSpaces(line);
        if (line.Length == 0) return null;
        // git: a trailing unescaped backslash makes the pattern invalid; it never matches.
        if (line[^1] == '\\' && !IsEscaped(line, line.Length - 1)) return null;
        var negated = false;
        if (line[0] == '!')
        {
            negated = true;
            line = line[1..];
        }
        var directoryOnly = false;
        if (line.EndsWith('/') && !IsEscaped(line, line.Length - 1))
        {
            directoryOnly = true;
            line = line.TrimEnd('/');
        }
        if (line.Length == 0) return null;
        var anchored = line.Contains('/');
        if (line[0] == '/') line = line[1..];
        if (line.Length == 0) return null;
        return Pattern.Create(line, negated, directoryOnly, anchored);
    }

    private static string TrimUnescapedTrailingSpaces(string line)
    {
        var end = line.Length;
        while (end > 0 && line[end - 1] == ' ' && !IsEscaped(line, end - 1)) end--;
        return line[..end];
    }

    // True when the character at index is preceded by an odd number of backslashes.
    private static bool IsEscaped(string value, int index)
    {
        var count = 0;
        for (var position = index - 1; position >= 0 && value[position] == '\\'; position--) count++;
        return count % 2 == 1;
    }

    // A pattern is a list of '/'-separated segments; "**" as a whole segment matches any
    // number of path segments (a trailing "/**" at least one). Within a segment '*' and '?'
    // never cross '/'. Matching is the greedy star algorithm at both levels, O(pattern x path)
    // in the worst case, so no .gitignore content can make a scan backtrack exponentially.
    private sealed class Pattern
    {
        private readonly string? _literal;
        private readonly string? _suffix;
        private readonly Segment[] _segments;

        private Pattern(bool negated, bool directoryOnly, bool anchored, string? literal, string? suffix, Segment[] segments)
        {
            Negated = negated;
            DirectoryOnly = directoryOnly;
            Anchored = anchored;
            _literal = literal;
            _suffix = suffix;
            _segments = segments;
        }

        internal bool Negated { get; }
        internal bool DirectoryOnly { get; }
        internal bool Anchored { get; }

        internal static Pattern Create(string glob, bool negated, bool directoryOnly, bool anchored)
        {
            // Most real patterns are names, paths or "*.ext"; they avoid the general matcher.
            if (glob.IndexOfAny(['*', '?', '[', '\\']) < 0)
                return new(negated, directoryOnly, anchored, glob, null, []);
            if (!anchored && glob.Length > 1 && glob[0] == '*' && glob.IndexOfAny(['*', '?', '[', '\\'], 1) < 0)
                return new(negated, directoryOnly, anchored, null, glob[1..], []);
            var segments = SplitSegments(glob).Select(Segment.Parse).ToList();
            if (segments.Count > 1 && segments[^1].DoubleStar)
                segments.Insert(segments.Count - 1, Segment.Parse("*"));
            return new(negated, directoryOnly, anchored, null, null, segments.ToArray());
        }

        internal bool MatchesName(string name) =>
            _literal is not null ? string.Equals(name, _literal, StringComparison.Ordinal)
            : _suffix is not null ? name.EndsWith(_suffix, StringComparison.Ordinal)
            : _segments.Length == 1 && _segments[0].Matches(name);

        internal bool MatchesPath(string path, string[] parts)
        {
            if (_literal is not null) return string.Equals(path, _literal, StringComparison.Ordinal);
            var pattern = 0;
            var part = 0;
            var starPattern = -1;
            var starPart = -1;
            while (part < parts.Length)
            {
                if (pattern < _segments.Length && _segments[pattern].DoubleStar)
                {
                    starPattern = ++pattern;
                    starPart = part;
                }
                else if (pattern < _segments.Length && _segments[pattern].Matches(parts[part]))
                {
                    pattern++;
                    part++;
                }
                else if (starPattern >= 0)
                {
                    pattern = starPattern;
                    part = ++starPart;
                }
                else return false;
            }
            while (pattern < _segments.Length && _segments[pattern].DoubleStar) pattern++;
            return pattern == _segments.Length;
        }

        private static List<string> SplitSegments(string glob)
        {
            var segments = new List<string>();
            var start = 0;
            for (var index = 0; index < glob.Length; index++)
            {
                if (glob[index] == '\\') index++;
                else if (glob[index] == '/')
                {
                    segments.Add(glob[start..index]);
                    start = index + 1;
                }
            }
            segments.Add(glob[start..]);
            return segments;
        }
    }

    private enum TokenKind
    {
        Literal,
        AnyCharacter,
        Star,
        Class
    }

    // Never: a class naming an unknown [:name:], which makes git's whole pattern fail to match.
    private readonly record struct Token(TokenKind Kind, char Character, (char Low, char High)[]? Ranges, bool Negated,
        Func<char, bool>[]? Classes = null, bool Never = false)
    {
        internal bool Matches(char value)
        {
            switch (Kind)
            {
                case TokenKind.AnyCharacter: return true;
                case TokenKind.Literal: return value == Character;
                default:
                    if (Never) return false;
                    var inside = false;
                    foreach (var (low, high) in Ranges!)
                        if (value >= low && value <= high) { inside = true; break; }
                    if (!inside && Classes is not null)
                        foreach (var member in Classes)
                            if (member(value)) { inside = true; break; }
                    return inside != Negated;
            }
        }
    }

    // git's wildmatch character classes (ASCII, as git's sane_ctype).
    private static Func<char, bool>? CharacterClass(string name) => name switch
    {
        "alnum" => char.IsAsciiLetterOrDigit,
        "alpha" => char.IsAsciiLetter,
        "blank" => value => value is ' ' or '\t',
        "cntrl" => value => value < 0x20 || value == 0x7f,
        "digit" => char.IsAsciiDigit,
        "graph" => value => value is > ' ' and < (char)0x7f,
        "lower" => char.IsAsciiLetterLower,
        "print" => value => value is >= ' ' and < (char)0x7f,
        "punct" => value => value is > ' ' and < (char)0x7f && !char.IsAsciiLetterOrDigit(value),
        "space" => value => value is ' ' or '\t' or '\n' or '\v' or '\f' or '\r',
        "upper" => char.IsAsciiLetterUpper,
        "xdigit" => char.IsAsciiHexDigit,
        _ => null
    };

    private sealed class Segment
    {
        private readonly Token[] _tokens;

        private Segment(Token[] tokens, bool doubleStar)
        {
            _tokens = tokens;
            DoubleStar = doubleStar;
        }

        internal bool DoubleStar { get; }

        internal static Segment Parse(string text)
        {
            if (text == "**") return new([], true);
            var tokens = new List<Token>();
            for (var index = 0; index < text.Length;)
            {
                var character = text[index];
                if (character == '\\' && index + 1 < text.Length)
                {
                    tokens.Add(new(TokenKind.Literal, text[index + 1], null, false));
                    index += 2;
                }
                else if (character == '*')
                {
                    // Any run of asterisks inside a segment is one ordinary '*'.
                    while (index < text.Length && text[index] == '*') index++;
                    tokens.Add(new(TokenKind.Star, '*', null, false));
                }
                else if (character == '?')
                {
                    tokens.Add(new(TokenKind.AnyCharacter, '?', null, false));
                    index++;
                }
                else if (character == '[' && TryClass(text, index, out var token, out var next))
                {
                    tokens.Add(token);
                    index = next;
                }
                else
                {
                    tokens.Add(new(TokenKind.Literal, character, null, false));
                    index++;
                }
            }
            return new(tokens.ToArray(), false);
        }

        // Greedy matching with backtracking to the last '*'. A "**" segment on its own (the
        // whole pattern "**") matches any name.
        internal bool Matches(string value)
        {
            if (DoubleStar) return true;
            var token = 0;
            var position = 0;
            var starToken = -1;
            var starPosition = -1;
            while (position < value.Length)
            {
                if (token < _tokens.Length && _tokens[token].Kind == TokenKind.Star)
                {
                    starToken = ++token;
                    starPosition = position;
                }
                else if (token < _tokens.Length && _tokens[token].Matches(value[position]))
                {
                    token++;
                    position++;
                }
                else if (starToken >= 0)
                {
                    token = starToken;
                    position = ++starPosition;
                }
                else return false;
            }
            while (token < _tokens.Length && _tokens[token].Kind == TokenKind.Star) token++;
            return token == _tokens.Length;
        }

        // A bracket expression ('!' or '^' negates, ']' first is literal, a backslash escapes, a-z
        // ranges, [:name:] classes). An unterminated '[' is literal.
        private static bool TryClass(string text, int start, out Token token, out int next)
        {
            var index = start + 1;
            var negated = index < text.Length && text[index] is '!' or '^';
            if (negated) index++;
            var ranges = new List<(char, char)>();
            var classes = new List<Func<char, bool>>();
            var never = false;
            var first = true;
            while (index < text.Length && (text[index] != ']' || first))
            {
                first = false;
                // As git's wildmatch: "[:" up to the next ']' is a class when that ']' follows a ':';
                // otherwise the '[' is an ordinary member.
                if (text[index] == '[' && index + 1 < text.Length && text[index + 1] == ':'
                    && text.IndexOf(']', index + 2) is var close and > 0 && close > index + 2 && text[close - 1] == ':')
                {
                    if (CharacterClass(text[(index + 2)..(close - 1)]) is { } member) classes.Add(member);
                    else never = true;
                    index = close + 1;
                    continue;
                }
                var low = text[index];
                if (low == '\\' && index + 1 < text.Length) low = text[++index];
                index++;
                var high = low;
                if (index + 1 < text.Length && text[index] == '-' && text[index + 1] != ']')
                {
                    high = text[index + 1];
                    index += 2;
                    if (high == '\\' && index < text.Length) high = text[index++];
                }
                if (high >= low) ranges.Add((low, high));
            }
            if (index >= text.Length)
            {
                token = default;
                next = start;
                return false;
            }
            token = new(TokenKind.Class, '[', ranges.ToArray(), negated, classes.Count == 0 ? null : classes.ToArray(), never);
            next = index + 1;
            return true;
        }
    }
}
