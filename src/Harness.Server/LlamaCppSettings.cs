internal sealed record LlamaCppSettings(
    Uri BaseUrl,
    string Model,
    TimeSpan RequestTimeout,
    int ReservedCompletionTokens = RuntimeSettingsDefaults.DefaultReservedCompletionTokens)
{
    internal static LlamaCppSettings FromConfiguration(IConfiguration configuration)
    {
        var baseUrlValue = ConfigurationValue.Required(configuration["LlamaCpp:BaseUrl"], "LlamaCpp:BaseUrl");
        if (!ProviderConfig.TryNormalizeBaseUrl(baseUrlValue, out var baseUrl))
        {
            throw new InvalidOperationException(
                "Required configuration 'LlamaCpp:BaseUrl' must be an absolute HTTP or HTTPS URL of at most 2000 characters and must not contain a query or fragment or user information.");
        }

        var model = ConfigurationValue.Required(configuration["LlamaCpp:Model"], "LlamaCpp:Model");
        if (model.Length > ProviderConfig.MaxModelLength)
            throw new InvalidOperationException(
                "Required configuration 'LlamaCpp:Model' must contain at most 500 characters.");
        var timeoutValue = ConfigurationValue.Required(
            configuration["LlamaCpp:RequestTimeoutSeconds"],
            "LlamaCpp:RequestTimeoutSeconds");
        if (!int.TryParse(timeoutValue, out var timeoutSeconds)
            || timeoutSeconds is < 1 or > HarnessProviderLimits.MaxRequestTimeoutSeconds)
        {
            throw new InvalidOperationException(
                $"Required configuration 'LlamaCpp:RequestTimeoutSeconds' must be an integer from 1 to {HarnessProviderLimits.MaxRequestTimeoutSeconds}.");
        }

        var reservedCompletionTokens = RuntimeSettingsDefaults.FromConfiguration(configuration).ReservedCompletionTokens;

        return new LlamaCppSettings(
            baseUrl!,
            model,
            TimeSpan.FromSeconds(timeoutSeconds),
            reservedCompletionTokens);
    }
}
