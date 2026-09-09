internal sealed record CompactionSettings(
    Uri BaseUrl,
    string Model,
    TimeSpan RequestTimeout)
{
    internal static CompactionSettings FromConfiguration(IConfiguration configuration)
    {
        var baseUrlValue = Required(configuration["Compaction:BaseUrl"], "Compaction:BaseUrl");
        if (!ProviderConfig.TryNormalizeBaseUrl(baseUrlValue, out var baseUrl))
        {
            throw new InvalidOperationException(
                "Required configuration 'Compaction:BaseUrl' must be an absolute HTTP or HTTPS URL of at most 2000 characters and must not contain a query or fragment or user information.");
        }

        var model = Required(configuration["Compaction:Model"], "Compaction:Model");
        if (model.Length > ProviderConfig.MaxModelLength)
            throw new InvalidOperationException(
                "Required configuration 'Compaction:Model' must contain at most 500 characters.");
        var timeoutSeconds = Integer(
            Required(configuration["Compaction:RequestTimeoutSeconds"], "Compaction:RequestTimeoutSeconds"),
            "Compaction:RequestTimeoutSeconds",
            1,
            600);
        return new CompactionSettings(
            baseUrl!,
            model,
            TimeSpan.FromSeconds(timeoutSeconds));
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

// ReservedCompletionTokens bounds short tool-pair summaries. Conversation summary
// allowances are derived from their runtime character targets by ProviderCompactionService.
internal sealed record CompactionPolicySettings(
    int TriggerPercentage = 70,
    int ProtectedSuffixTokens = 32_768,
    int ReservedCompletionTokens = 1_024)
{
    internal static CompactionPolicySettings FromConfiguration(
        IConfiguration configuration)
    {
        var triggerPercentage = Integer(
            configuration["Compaction:TriggerPercentage"] ?? "70",
            "Compaction:TriggerPercentage", 1, 100);
        var protectedSuffixTokens = Integer(
            configuration["Compaction:ProtectedSuffixTokens"] ?? "32768",
            "Compaction:ProtectedSuffixTokens", 1, 1_048_576);
        var reservedCompletionTokens = Integer(
            configuration["Compaction:ReservedCompletionTokens"] ?? "1024",
            "Compaction:ReservedCompletionTokens", 1, 131_072);
        return new(triggerPercentage, protectedSuffixTokens, reservedCompletionTokens);
    }

    private static int Integer(
        string value,
        string name,
        int minimum,
        int maximum)
    {
        if (!int.TryParse(value, out var parsed) || parsed < minimum || parsed > maximum)
            throw new InvalidOperationException(
                $"Configuration '{name}' must be an integer from {minimum} to {maximum}.");
        return parsed;
    }
}
