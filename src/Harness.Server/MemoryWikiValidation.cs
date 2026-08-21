internal static class MemoryWikiValidation
{
    internal const int MaxQueryLength = 200;
    internal const int MaxPathLength = 500;
    internal const int MaxTitleLength = 200;
    internal const int MaxMarkdownBytes = 1_048_576;
    internal const int MaxSnippetLength = 500;

    internal static bool TryNormalizePath(string? input, out string? path, out string? error)
    {
        path = input?.Trim().ToLowerInvariant();
        error = null;
        if (string.IsNullOrEmpty(path) || path.Length > MaxPathLength)
        {
            error = $"Wiki path must contain 1 to {MaxPathLength} characters after trimming.";
            return false;
        }
        if (!char.IsAsciiLetterOrDigit(path[0]) || path.EndsWith('/') || path.Contains("//", StringComparison.Ordinal))
        {
            error = "Wiki path must start with a letter or digit and must not contain empty segments or end with '/'.";
            return false;
        }
        foreach (var character in path)
        {
            if (!(char.IsAsciiLetterOrDigit(character) || character is '.' or '_' or '/' or '-'))
            {
                error = "Wiki path may contain only lowercase letters, digits, '.', '_', '-', and '/'.";
                return false;
            }
        }
        if (path.Split('/').Any(segment => segment is "." or ".."))
        {
            error = "Wiki path must not contain '.' or '..' segments.";
            return false;
        }
        return true;
    }
}
