using System.Text.Json;

/// <summary>
/// max_output_tokens: a tool's own output limit in tokens, beside its byte parameter (docs/execution.md#output-limits). A token
/// counts as about four bytes of text; when a call gives both, the smaller limit holds.
/// </summary>
internal static class OutputTokens
{
    internal const string Property = "max_output_tokens";
    internal const int BytesPerToken = 4;

    /// <summary>The property for a byte limit of this range. Its name says what it is: every definition is sent with every request.</summary>
    internal static object Schema(int minimumBytes, int maximumBytes) =>
        new { type = "integer", minimum = minimumBytes / BytesPerToken, maximum = maximumBytes / BytesPerToken };

    internal static string RangeError(string argument, int minimumBytes, int maximumBytes) =>
        $"{argument} must be a whole number from {minimumBytes / BytesPerToken} to {maximumBytes / BytesPerToken}, about {BytesPerToken} bytes each.";

    /// <summary>The bytes a given number of tokens stands for; false when it is no whole number of the range.</summary>
    internal static bool TryRead(JsonElement value, int minimumBytes, int maximumBytes, out int bytes)
    {
        bytes = 0;
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out var tokens)
            || tokens < minimumBytes / BytesPerToken || tokens > maximumBytes / BytesPerToken) return false;
        bytes = tokens * BytesPerToken;
        return true;
    }

    /// <summary>The limit of a call whose byte limit is <paramref name="limitBytes"/> (given, or the tool's default when
    /// <paramref name="bytesGiven"/> is false): the smaller of both when both are given.</summary>
    internal static bool TryLimit(JsonElement root, string argument, bool bytesGiven, int minimumBytes, int maximumBytes, ref int limitBytes,
        out string? error)
    {
        error = null;
        if (!root.TryGetProperty(Property, out var value)) return true;
        if (!TryRead(value, minimumBytes, maximumBytes, out var bytes))
        {
            error = RangeError(argument, minimumBytes, maximumBytes);
            return false;
        }
        limitBytes = bytesGiven ? Math.Min(limitBytes, bytes) : bytes;
        return true;
    }
}
