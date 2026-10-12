internal sealed record EmbeddingSettings(
    Uri BaseUrl,
    string Model,
    int Dimensions,
    TimeSpan RequestTimeout)
{
    internal const int MaxDimensions = HarnessProviderLimits.MaxEmbeddingDimensions;

    internal static EmbeddingSettings FromConfiguration(IConfiguration configuration)
    {
        var baseUrlValue = ConfigurationValue.Required(configuration["Embeddings:BaseUrl"], "Embeddings:BaseUrl");
        if (!ProviderConfig.TryNormalizeBaseUrl(baseUrlValue, out var baseUrl))
        {
            throw new InvalidOperationException(
                "Required configuration 'Embeddings:BaseUrl' must be an absolute HTTP(S) URL without query, fragment, or user information.");
        }

        var model = ConfigurationValue.Required(configuration["Embeddings:Model"], "Embeddings:Model");
        if (model.Length > ProviderConfig.MaxModelLength)
        {
            throw new InvalidOperationException("Required configuration 'Embeddings:Model' must contain at most 500 characters.");
        }

        if (!int.TryParse(configuration["Embeddings:Dimensions"], out var dimensions)
            || dimensions is < 1 or > MaxDimensions)
        {
            throw new InvalidOperationException(
                $"Required configuration 'Embeddings:Dimensions' must be an integer from 1 to {MaxDimensions}.");
        }

        if (!int.TryParse(configuration["Embeddings:RequestTimeoutSeconds"], out var timeoutSeconds)
            || timeoutSeconds is < 1 or > HarnessProviderLimits.MaxRequestTimeoutSeconds)
        {
            throw new InvalidOperationException(
                $"Required configuration 'Embeddings:RequestTimeoutSeconds' must be an integer from 1 to {HarnessProviderLimits.MaxRequestTimeoutSeconds}.");
        }

        return new EmbeddingSettings(baseUrl!, model, dimensions, TimeSpan.FromSeconds(timeoutSeconds));
    }
}
