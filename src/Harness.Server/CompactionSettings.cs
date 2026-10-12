internal sealed record CompactionSettings(
    Uri BaseUrl,
    string Model,
    TimeSpan RequestTimeout)
{
    internal static CompactionSettings FromConfiguration(IConfiguration configuration)
    {
        var baseUrlValue = ConfigurationValue.Required(configuration["Compaction:BaseUrl"], "Compaction:BaseUrl");
        if (!ProviderConfig.TryNormalizeBaseUrl(baseUrlValue, out var baseUrl))
        {
            throw new InvalidOperationException(
                "Required configuration 'Compaction:BaseUrl' must be an absolute HTTP or HTTPS URL of at most 2000 characters and must not contain a query or fragment or user information.");
        }

        var model = ConfigurationValue.Required(configuration["Compaction:Model"], "Compaction:Model");
        if (model.Length > ProviderConfig.MaxModelLength)
            throw new InvalidOperationException(
                "Required configuration 'Compaction:Model' must contain at most 500 characters.");
        var timeoutSeconds = ConfigurationValue.Integer(
            ConfigurationValue.Required(configuration["Compaction:RequestTimeoutSeconds"], "Compaction:RequestTimeoutSeconds"),
            "Compaction:RequestTimeoutSeconds",
            1,
            HarnessProviderLimits.MaxRequestTimeoutSeconds);
        return new CompactionSettings(
            baseUrl!,
            model,
            TimeSpan.FromSeconds(timeoutSeconds));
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
        var triggerPercentage = ConfigurationValue.Integer(
            configuration["Compaction:TriggerPercentage"] ?? "70",
            "Compaction:TriggerPercentage", 1, 100);
        var protectedSuffixTokens = ConfigurationValue.Integer(
            configuration["Compaction:ProtectedSuffixTokens"] ?? "32768",
            "Compaction:ProtectedSuffixTokens", 1, 1_048_576);
        var reservedCompletionTokens = ConfigurationValue.Integer(
            configuration["Compaction:ReservedCompletionTokens"] ?? "1024",
            "Compaction:ReservedCompletionTokens", 1, 131_072);
        return new(triggerPercentage, protectedSuffixTokens, reservedCompletionTokens);
    }
}
