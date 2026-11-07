/// <summary>
/// Static request headers an Administrator stores as a credential (MCP servers, HTTP providers): one rule for both.
/// Names are unique HTTP tokens the transport does not own; values are bounded printable ASCII, so a value can never
/// inject another header line.
/// </summary>
internal static class CredentialHeaders
{
    internal const int MaxHeaders = 32;
    internal const int MaxNameLength = 128;
    internal const int MaxValueLength = 8192;

    // Framing, hop-by-hop, proxy and content-negotiation headers belong to every HTTP transport.
    private static readonly HashSet<string> TransportOwned = new(StringComparer.OrdinalIgnoreCase)
    {
        "host", "content-length", "content-type", "content-encoding", "accept", "accept-encoding", "connection",
        "transfer-encoding", "upgrade", "te", "trailer", "keep-alive", "proxy-authorization", "proxy-connection", "expect"
    };

    /// <summary>The first problem with <paramref name="headers"/>, or null; <paramref name="ownedBy"/> adds a transport's own names.</summary>
    internal static string? Validate(IReadOnlyDictionary<string, string> headers, string transport, Func<string, bool>? ownedBy = null)
    {
        if (headers.Count > MaxHeaders) return $"At most {MaxHeaders} static headers are allowed.";
        foreach (var (name, value) in headers)
        {
            if (name.Length is 0 or > MaxNameLength || !name.All(IsTokenCharacter))
                return "Header names must be HTTP tokens of 1-128 characters.";
            if (TransportOwned.Contains(name) || ownedBy?.Invoke(name) == true)
                return $"The header '{TextBounds.BoundDiagnostic(name, 80)}' is set by the {transport} transport and cannot be configured.";
            // A JSON null reaches here as a null value (the API's binder does not enforce the annotation).
            if (value is null or { Length: 0 or > MaxValueLength } || !value.All(c => c is >= ' ' and <= '~') || value != value.Trim())
                return $"The value of header '{TextBounds.BoundDiagnostic(name, 80)}' must be 1-{MaxValueLength} printable ASCII characters without surrounding spaces.";
        }
        return headers.Keys.GroupBy(name => name, StringComparer.OrdinalIgnoreCase).Any(group => group.Count() > 1)
            ? "Header names must be unique (case-insensitively)." : null;
    }

    private static bool IsTokenCharacter(char c) => char.IsAsciiLetterOrDigit(c) || "!#$%&'*+-.^_`|~".Contains(c);
}
