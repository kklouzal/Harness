using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

/// <summary>
/// Model-facing names of MCP tools (docs/mcp.md#naming): <c>server__tool</c> with characters outside
/// <c>[A-Za-z0-9_-]</c> mapped to <c>_</c>, at most 50 characters so Claude Code's
/// <c>mcp__harness__</c> prefix stays within its 64. A longer name keeps its first 43 characters and
/// gains <c>_</c> plus 6 hex characters of the SHA-256 of the original tool name. Server names cannot
/// contain <c>_</c> and no built-in tool name contains <c>__</c>, so the first <c>__</c> always ends the
/// server prefix and an MCP name can never equal a built-in one.
/// </summary>
internal static partial class McpToolNaming
{
    internal const int MaxHarnessNameLength = 50;
    internal const int MaxServerNameLength = 32;
    // MCP allows 1-128 characters; longer advertised names are not stored.
    internal const int MaxToolNameLength = 128;
    internal const string Separator = "__";
    private const int HashCharacters = 6;
    internal const int MaxRulePatternLength = 100;

    [GeneratedRegex("^[a-z0-9][a-z0-9-]{0,31}$", RegexOptions.CultureInvariant)]
    private static partial Regex ServerNamePattern();

    // Deny-rule patterns for MCP tools: a server part and a tool part around the literal
    // separator, with '*' matching any run of characters (docs/execution.md#deny-rules).
    [GeneratedRegex("^[a-z0-9*][a-z0-9*-]*__[A-Za-z0-9_*-]+$", RegexOptions.CultureInvariant)]
    private static partial Regex RulePattern();

    internal static bool ValidServerName(string? name) => name is not null && ServerNamePattern().IsMatch(name);

    internal static bool ValidToolName(string? name) =>
        name is { Length: >= 1 and <= MaxToolNameLength } && TextBounds.IsPersistable(name) && !name.Any(char.IsControl);

    internal static string Sanitize(string value)
    {
        var builder = new StringBuilder(value.Length);
        foreach (var rune in value.EnumerateRunes())
            builder.Append(rune.IsAscii && (char.IsAsciiLetterOrDigit((char)rune.Value) || rune.Value is '_' or '-')
                ? (char)rune.Value : '_');
        return builder.ToString();
    }

    internal static string HarnessName(string serverName, string toolName)
    {
        var name = Sanitize(serverName) + Separator + Sanitize(toolName);
        if (name.Length <= MaxHarnessNameLength) return name;
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(toolName)))[..HashCharacters];
        return name[..(MaxHarnessNameLength - HashCharacters - 1)] + "_" + hash;
    }

    /// <summary>Whether a name has the MCP form; built-in tools never contain the separator.</summary>
    internal static bool IsMcpName(string name) => name.Contains(Separator, StringComparison.Ordinal);

    internal static bool ValidRulePattern(string pattern) =>
        pattern.Length <= MaxRulePatternLength && RulePattern().IsMatch(pattern);

    /// <summary>Case-sensitive glob match where <c>*</c> matches any run of characters (including none).</summary>
    internal static bool RuleMatches(string pattern, string name)
    {
        if (!pattern.Contains('*')) return string.Equals(pattern, name, StringComparison.Ordinal);
        // Greedy matching with one backtrack point: linear in practice and O(n*m) at worst on
        // the bounded lengths (pattern <= 100, name <= 100).
        int p = 0, n = 0, star = -1, resume = 0;
        while (n < name.Length)
        {
            if (p < pattern.Length && pattern[p] == '*') { star = p++; resume = n; }
            else if (p < pattern.Length && pattern[p] == name[n]) { p++; n++; }
            else if (star >= 0) { p = star + 1; n = ++resume; }
            else return false;
        }
        while (p < pattern.Length && pattern[p] == '*') p++;
        return p == pattern.Length;
    }
}
