internal sealed record EmbeddingSettings(
    Uri BaseUrl,
    string Model,
    int Dimensions,
    TimeSpan RequestTimeout)
{
    internal const int MaxDimensions = HarnessProviderLimits.MaxEmbeddingDimensions;

    internal static EmbeddingSettings FromConfiguration(IConfiguration configuration)
    {
        var baseUrlValue = Required(configuration["Embeddings:BaseUrl"], "Embeddings:BaseUrl");
        if (!ProviderConfig.TryNormalizeBaseUrl(baseUrlValue, out var baseUrl))
        {
            throw new InvalidOperationException(
                "Required configuration 'Embeddings:BaseUrl' must be an absolute HTTP(S) URL without query, fragment, or user information.");
        }

        var model = Required(configuration["Embeddings:Model"], "Embeddings:Model");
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
            || timeoutSeconds is < 1 or > 600)
        {
            throw new InvalidOperationException(
                "Required configuration 'Embeddings:RequestTimeoutSeconds' must be an integer from 1 to 600.");
        }

        return new EmbeddingSettings(baseUrl!, model, dimensions, TimeSpan.FromSeconds(timeoutSeconds));
    }

    private static string Required(string? value, string name)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new InvalidOperationException($"Required configuration '{name}' is missing or empty.");
        }

        return value.Trim();
    }
}
