internal sealed record CompactionSettings(
    Uri BaseUrl,
    string Model,
    TimeSpan RequestTimeout,
    int TriggerPercentage = 80,
    int ProtectedSuffixTokens = 32_768,
    int ReservedCompletionTokens = 8_192)
{
    internal static CompactionSettings FromConfiguration(IConfiguration configuration)
    {
        var baseUrlValue = Required(configuration["Compaction:BaseUrl"], "Compaction:BaseUrl");
        if (!Uri.TryCreate(baseUrlValue, UriKind.Absolute, out var baseUrl)
            || (baseUrl.Scheme != Uri.UriSchemeHttp && baseUrl.Scheme != Uri.UriSchemeHttps))
        {
            throw new InvalidOperationException(
                "Required configuration 'Compaction:BaseUrl' must be an absolute HTTP or HTTPS URL.");
        }

        if (!string.IsNullOrEmpty(baseUrl.Query) || !string.IsNullOrEmpty(baseUrl.Fragment))
        {
            throw new InvalidOperationException(
                "Required configuration 'Compaction:BaseUrl' must not contain a query or fragment.");
        }

        if (!baseUrl.AbsolutePath.EndsWith('/'))
        {
            var builder = new UriBuilder(baseUrl) { Path = $"{baseUrl.AbsolutePath}/" };
            baseUrl = builder.Uri;
        }

        var model = Required(configuration["Compaction:Model"], "Compaction:Model");
        var timeoutSeconds = Integer(
            Required(configuration["Compaction:RequestTimeoutSeconds"], "Compaction:RequestTimeoutSeconds"),
            "Compaction:RequestTimeoutSeconds",
            1,
            600);
        var triggerPercentage = Integer(
            configuration["Compaction:TriggerPercentage"] ?? "80",
            "Compaction:TriggerPercentage",
            1,
            100);
        var protectedSuffixTokens = Integer(
            configuration["Compaction:ProtectedSuffixTokens"] ?? "32768",
            "Compaction:ProtectedSuffixTokens",
            1,
            1_048_576);
        var reservedCompletionTokens = Integer(
            configuration["Compaction:ReservedCompletionTokens"] ?? "8192",
            "Compaction:ReservedCompletionTokens",
            1,
            131_072);

        if (reservedCompletionTokens >= protectedSuffixTokens)
        {
            throw new InvalidOperationException(
                "Configuration 'Compaction:ReservedCompletionTokens' must be less than 'Compaction:ProtectedSuffixTokens'.");
        }

        return new CompactionSettings(
            baseUrl,
            model,
            TimeSpan.FromSeconds(timeoutSeconds),
            triggerPercentage,
            protectedSuffixTokens,
            reservedCompletionTokens);
    }

    private static string Required(string? value, string name)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new InvalidOperationException($"Required configuration '{name}' is missing or empty.");
        }

        return value.Trim();
    }

    private static int Integer(string value, string name, int minimum, int maximum)
    {
        if (!int.TryParse(value, out var parsed) || parsed < minimum || parsed > maximum)
        {
            throw new InvalidOperationException(
                $"Configuration '{name}' must be an integer from {minimum} to {maximum}.");
        }

        return parsed;
    }
}
