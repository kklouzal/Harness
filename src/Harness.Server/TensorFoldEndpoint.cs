// TensorFold exposes OpenAI routes beneath /v1 and runtime routes at the
// containing server root. Keep an operator-supplied reverse-proxy prefix.
internal static class TensorFoldEndpoint
{
    internal static Uri Root(ProviderConfig provider)
    {
        var url = provider.RequireBaseUrl();
        var builder = new UriBuilder(url);
        var path = builder.Path.TrimEnd('/');
        if (path.EndsWith("/v1", StringComparison.Ordinal))
            path = path[..^3];
        builder.Path = path + "/";
        return builder.Uri;
    }

    // The server was called TensorFold until 2026-12-31 and is called ProviderOne since. It reports its own name in /health,
    // in its statistics and in the block a reply carries: both names are the same server and the same provider type.
    internal static bool IsServerName(string? name) => name is "providerone" or "tensorfold";
}
