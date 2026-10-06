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
}
