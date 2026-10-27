using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

/// <summary>
/// MCP prompts as slash commands (docs/mcp.md#prompts): how a listed prompt becomes a command
/// definition. A prompt's command is <c>/&lt;server&gt;-&lt;prompt&gt;</c> mapped to the registry grammar
/// (<c>^[a-z0-9][a-z0-9_-]{0,31}$</c>): lowercased, every other character becomes <c>_</c>; a name longer than
/// 32 characters keeps its first 25 and gains <c>-</c> plus six hex characters of the SHA-256 of
/// <c>server + "\n" + prompt</c>, so the shortening is deterministic and distinct prompts rarely meet.
/// </summary>
internal static partial class McpPromptDefinitions
{
    internal const int MaxNameLength = 256;
    internal const int MaxTitleLength = 200;
    internal const int MaxDescriptionLength = 2_000;
    internal const int MaxArguments = 32;
    internal const int MaxArgumentDescriptionLength = 1_000;
    private const int HashCharacters = 6;

    // key=value needs a token-like key; MCP leaves argument names free-form.
    [GeneratedRegex("^[A-Za-z0-9_.-]{1,64}$", RegexOptions.CultureInvariant)]
    private static partial Regex ArgumentNamePattern();

    internal static bool ValidName(string? name) =>
        name is { Length: >= 1 and <= MaxNameLength } && TextBounds.IsPersistable(name) && !name.Any(char.IsControl);

    internal static bool ValidArgumentName(string name) => ArgumentNamePattern().IsMatch(name);

    internal static string CommandName(string serverName, string promptName)
    {
        var builder = new StringBuilder(serverName.Length + 1 + promptName.Length);
        builder.Append(serverName).Append('-');
        foreach (var rune in promptName.EnumerateRunes())
        {
            var c = rune.IsAscii ? char.ToLowerInvariant((char)rune.Value) : '_';
            builder.Append(char.IsAsciiLetterOrDigit(c) || c is '_' or '-' ? c : '_');
        }
        var name = builder.ToString();
        if (name.Length <= CommandNames.MaximumLength) return name;
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(serverName + "\n" + promptName)))[..HashCharacters];
        return name[..(CommandNames.MaximumLength - HashCharacters - 1)] + "-" + hash;
    }

    internal sealed record Prepared(string? Title, string? Description, IReadOnlyList<McpPromptArgument> Arguments,
        string? CommandName, string? Error);

    /// <summary>Bounds the listed text and derives the command; an unusable definition gets an error instead.</summary>
    internal static Prepared Prepare(string serverName, McpAdvertisedPrompt prompt)
    {
        var title = Clean(prompt.Title, MaxTitleLength);
        var description = Clean(prompt.Description, MaxDescriptionLength);
        var arguments = prompt.Arguments.Take(MaxArguments).Select(argument => new McpPromptArgument(
            TextBounds.BoundDiagnostic(argument.Name, 64), Clean(argument.Title, MaxTitleLength),
            Clean(argument.Description, MaxArgumentDescriptionLength), argument.Required)).ToArray();
        string? error = null;
        if (prompt.Arguments.Count > MaxArguments)
            error = $"The prompt declares {prompt.Arguments.Count} arguments; Harness offers prompts with at most {MaxArguments}.";
        else if (prompt.Arguments.FirstOrDefault(argument => !ValidArgumentName(argument.Name)) is { } invalid)
            error = $"The argument name '{TextBounds.BoundDiagnostic(invalid.Name, 64)}' cannot be typed as name=value " +
                "(1-64 letters, digits, '_', '.' or '-'); the prompt is not offered.";
        else if (prompt.Arguments.GroupBy(argument => argument.Name, StringComparer.Ordinal).Any(group => group.Count() > 1))
            error = "The prompt declares an argument name more than once; it is not offered.";
        return new(title, description, arguments, error is null ? CommandName(serverName, prompt.Name) : null, error);
    }

    // One bounded line or paragraph of third-party text, free of NUL and control characters other than newlines and tabs.
    private static string? Clean(string? text, int maximum)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var builder = new StringBuilder(Math.Min(text.Length, maximum));
        foreach (var c in text) builder.Append(c is '\n' or '\t' || !char.IsControl(c) ? c : ' ');
        var cleaned = TextBounds.Ellipsize(TextBounds.Repair(builder.ToString().Trim()), maximum);
        return cleaned.Length == 0 ? null : cleaned;
    }

    internal static string WriteArguments(IReadOnlyList<McpPromptArgument> arguments) => JsonSerializer.Serialize(
        arguments.Select(argument => new { name = argument.Name, title = argument.Title, description = argument.Description, required = argument.Required }));

    internal static IReadOnlyList<McpPromptArgument> ReadArguments(string json)
    {
        using var document = JsonDocument.Parse(json);
        string? Text(JsonElement item, string name) =>
            item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        return document.RootElement.EnumerateArray().Select(item => new McpPromptArgument(Text(item, "name")!, Text(item, "title"),
            Text(item, "description"), item.TryGetProperty("required", out var required) && required.ValueKind == JsonValueKind.True)).ToArray();
    }

    /// <summary>The menu's argument hint: <c>repo=&lt;…&gt; [focus=&lt;…&gt;]</c>, bounded to 100 characters.</summary>
    internal static string? ArgumentHint(IReadOnlyList<McpPromptArgument> arguments) => arguments.Count == 0 ? null
        : TextBounds.Ellipsize(string.Join(' ', arguments.Select(argument =>
            argument.Required ? $"{argument.Name}=<…>" : $"[{argument.Name}=<…>]")), CommandNames.MaximumDescriptionLength);

    /// <summary>The menu description: <c>server: title or description</c>, one line of at most 100 characters.</summary>
    internal static string Description(string serverName, string promptName, string? title, string? description)
    {
        var text = (title ?? description ?? $"MCP prompt {promptName}").ReplaceLineEndings(" ").Trim();
        return TextBounds.Ellipsize($"{serverName}: {text}", CommandNames.MaximumDescriptionLength);
    }
}

/// <summary>
/// The argument syntax of MCP prompt commands: <c>name=value</c> for a declared argument (the value may be
/// <c>"double"</c> or <c>'single'</c> quoted, with the same quote rule as templates: a quote closes where it is
/// followed by whitespace or the end), and positional values filling the remaining declared arguments in
/// order, the last of them taking the rest of the text. <c>name=</c> with a name the prompt does not declare
/// is positional text. Prompt arguments are strings; an empty named value is an empty string.
/// </summary>
internal static class McpPromptArguments
{
    internal sealed record Parsed(IReadOnlyDictionary<string, string>? Values, string? Error, bool Missing = false);

    internal static Parsed Parse(string? text, IReadOnlyList<McpPromptArgument> declared, string label)
    {
        var named = new Dictionary<string, string>(StringComparer.Ordinal);
        var positional = new List<string>();
        var index = 0;
        text ??= string.Empty;
        while (index < text.Length)
        {
            while (index < text.Length && char.IsWhiteSpace(text[index])) index++;
            if (index >= text.Length) break;
            var equals = text.IndexOf('=', index);
            var space = IndexOfWhiteSpace(text, index);
            var key = equals > index && (space < 0 || equals < space) ? text[index..equals] : null;
            if (key is not null && declared.FirstOrDefault(argument => argument.Name == key) is { } argument)
            {
                if (named.ContainsKey(argument.Name))
                    return new(null, $"{label}: the argument '{argument.Name}' is given more than once.");
                index = equals + 1;
                named[argument.Name] = Token(text, ref index);
                continue;
            }
            positional.Add(Token(text, ref index));
        }
        var values = new Dictionary<string, string>(named, StringComparer.Ordinal);
        var open = declared.Where(argument => !named.ContainsKey(argument.Name)).ToArray();
        if (positional.Count > 0 && open.Length == 0)
            return new(null, declared.Count == 0
                ? $"{label} takes no arguments."
                : $"{label}: every argument is already named; remove the extra text or name it. Usage: /{Usage(label, declared)}");
        for (var slot = 0; slot < open.Length && slot < positional.Count; slot++)
            values[open[slot].Name] = slot == open.Length - 1 && positional.Count > open.Length
                ? string.Join(' ', positional.Skip(slot))
                : positional[slot];
        var missing = declared.Where(argument => argument.Required && !values.ContainsKey(argument.Name)).Select(argument => argument.Name).ToArray();
        if (missing.Length > 0)
            return new(null, $"{label} needs {(missing.Length == 1 ? "the argument" : "the arguments")} {string.Join(", ", missing)}. " +
                $"Usage: /{Usage(label, declared)}", Missing: true);
        return new(values, null);
    }

    private static string Usage(string label, IReadOnlyList<McpPromptArgument> declared) =>
        label.TrimStart('/') + (McpPromptDefinitions.ArgumentHint(declared) is { } hint ? " " + hint : string.Empty);

    private static int IndexOfWhiteSpace(string text, int start)
    {
        for (var i = start; i < text.Length; i++) if (char.IsWhiteSpace(text[i])) return i;
        return -1;
    }

    // A value starting with a quote runs to the next matching quote that is followed by whitespace or
    // the end; otherwise it runs to the next whitespace (CommandArguments' rule).
    private static string Token(string text, ref int index)
    {
        if (index < text.Length && text[index] is '"' or '\'')
        {
            var quote = text[index];
            var close = index + 1;
            while ((close = text.IndexOf(quote, close)) >= 0 && close + 1 < text.Length && !char.IsWhiteSpace(text[close + 1]))
                close++;
            if (close > index)
            {
                var value = text[(index + 1)..close];
                index = close + 1;
                return value;
            }
        }
        var end = index;
        while (end < text.Length && !char.IsWhiteSpace(text[end])) end++;
        var token = text[index..end];
        index = end;
        return token;
    }
}
