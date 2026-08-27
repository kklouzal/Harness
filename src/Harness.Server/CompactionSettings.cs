internal sealed record CompactionSettings(
    Uri BaseUrl,
    string Model,
    TimeSpan RequestTimeout,
    int TriggerPercentage = 80,
    int ProtectedSuffixTokens = 32_768,
    int ReservedCompletionTokens = 8_192)
{
    internal CompactionPolicySettings Policy => new(
        TriggerPercentage, ProtectedSuffixTokens, ReservedCompletionTokens);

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
        var policy = CompactionPolicySettings.FromConfiguration(configuration);

        return new CompactionSettings(
            baseUrl!,
            model,
            TimeSpan.FromSeconds(timeoutSeconds),
            policy.TriggerPercentage,
            policy.ProtectedSuffixTokens,
            policy.ReservedCompletionTokens);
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

internal sealed record CompactionPolicySettings(
    int TriggerPercentage = 80,
    int ProtectedSuffixTokens = 32_768,
    int ReservedCompletionTokens = 8_192)
{
    internal static CompactionPolicySettings FromConfiguration(
        IConfiguration configuration)
    {
        var triggerPercentage = Integer(
            configuration["Compaction:TriggerPercentage"] ?? "80",
            "Compaction:TriggerPercentage", 1, 100);
        var protectedSuffixTokens = Integer(
            configuration["Compaction:ProtectedSuffixTokens"] ?? "32768",
            "Compaction:ProtectedSuffixTokens", 1, 1_048_576);
        var reservedCompletionTokens = Integer(
            configuration["Compaction:ReservedCompletionTokens"] ?? "8192",
            "Compaction:ReservedCompletionTokens", 1, 131_072);
        if (reservedCompletionTokens >= protectedSuffixTokens)
            throw new InvalidOperationException(
                "Configuration 'Compaction:ReservedCompletionTokens' must be less than 'Compaction:ProtectedSuffixTokens'.");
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
