internal sealed record LlamaCppSettings(
    Uri BaseUrl,
    string Model,
    TimeSpan RequestTimeout,
    int ReservedCompletionTokens = LlamaCppSettings.DefaultReservedCompletionTokens)
{
    internal const int MinimumReservedCompletionTokens = 1;
    internal const int MaximumReservedCompletionTokens = 131_072;
    internal const int DefaultReservedCompletionTokens = 4_096;

    internal static LlamaCppSettings FromConfiguration(IConfiguration configuration)
    {
        var baseUrlValue = Required(configuration["LlamaCpp:BaseUrl"], "LlamaCpp:BaseUrl");
        if (!Uri.TryCreate(baseUrlValue, UriKind.Absolute, out var baseUrl)
            || (baseUrl.Scheme != Uri.UriSchemeHttp && baseUrl.Scheme != Uri.UriSchemeHttps))
        {
            throw new InvalidOperationException(
                "Required configuration 'LlamaCpp:BaseUrl' must be an absolute HTTP or HTTPS URL.");
        }

        if (!string.IsNullOrEmpty(baseUrl.Query) || !string.IsNullOrEmpty(baseUrl.Fragment))
        {
            throw new InvalidOperationException(
                "Required configuration 'LlamaCpp:BaseUrl' must not contain a query or fragment.");
        }

        if (!baseUrl.AbsolutePath.EndsWith('/'))
        {
            var builder = new UriBuilder(baseUrl) { Path = $"{baseUrl.AbsolutePath}/" };
            baseUrl = builder.Uri;
        }

        var model = Required(configuration["LlamaCpp:Model"], "LlamaCpp:Model");
        var timeoutValue = Required(
            configuration["LlamaCpp:RequestTimeoutSeconds"],
            "LlamaCpp:RequestTimeoutSeconds");
        if (!int.TryParse(timeoutValue, out var timeoutSeconds) || timeoutSeconds is < 1 or > 600)
        {
            throw new InvalidOperationException(
                "Required configuration 'LlamaCpp:RequestTimeoutSeconds' must be an integer from 1 to 600.");
        }

        var reservedCompletionTokens = ReservedCompletionTokensFromConfiguration(configuration);

        return new LlamaCppSettings(
            baseUrl,
            model,
            TimeSpan.FromSeconds(timeoutSeconds),
            reservedCompletionTokens);
    }

    internal static int ReservedCompletionTokensFromConfiguration(IConfiguration configuration)
    {
        var reservedCompletionValue = configuration["LlamaCpp:ReservedCompletionTokens"]
            ?? DefaultReservedCompletionTokens.ToString();
        if (!int.TryParse(reservedCompletionValue, out var reservedCompletionTokens)
            || !IsValidReservedCompletionTokens(reservedCompletionTokens))
        {
            throw new InvalidOperationException(
                "Configuration 'LlamaCpp:ReservedCompletionTokens' must be an integer from 1 to 131072.");
        }

        return reservedCompletionTokens;
    }

    internal static bool IsValidReservedCompletionTokens(int value) =>
        value is >= MinimumReservedCompletionTokens and <= MaximumReservedCompletionTokens;

    private static string Required(string? value, string name)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new InvalidOperationException($"Required configuration '{name}' is missing or empty.");
        }

        return value.Trim();
    }
}
