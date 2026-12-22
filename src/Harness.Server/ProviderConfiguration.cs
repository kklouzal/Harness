using System.Text.Json;
using System.Text.RegularExpressions;

internal sealed record NormalizedProviderConfiguration(
    string Json,
    Uri? BaseUrl,
    int? EmbeddingDimensions,
    ProviderUseFor UseFor = ProviderUseFor.Both);

internal static partial class ProviderConfiguration
{
    internal const int MaxSerializedBytes = 65_536;

    /// <param name="currentUseFor">An update's stored Use for, kept when the configuration does not choose one.</param>
    internal static bool TryNormalize(
        ProviderPluginDescriptor descriptor,
        JsonElement? configuration,
        out NormalizedProviderConfiguration? normalized,
        out string? error,
        ProviderUseFor? currentUseFor = null)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        var fields = descriptor.ConfigurationFields;
        var supplied = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        if (configuration is { } configurationValue
            && configurationValue.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
        {
            if (configurationValue.ValueKind != JsonValueKind.Object)
                return Fail("Provider configuration must be a JSON object.", out normalized, out error);
            foreach (var property in configurationValue.EnumerateObject())
            {
                if (!ConfigurationJson.TryReadPropertyName(property, out var name))
                    return Fail("Provider configuration contains an invalid field name.", out normalized, out error);
                if (!supplied.TryAdd(name, property.Value.Clone()))
                    return Fail($"Provider configuration repeated field '{name}'.", out normalized, out error);
            }
        }

        var known = fields.Select(field => field.Key).ToHashSet(StringComparer.Ordinal);
        var unknown = supplied.Keys.FirstOrDefault(key => !known.Contains(key));
        if (unknown is not null)
            return Fail($"Provider configuration field '{unknown}' is not supported by this plugin.", out normalized, out error);

        var canonical = new Dictionary<string, object?>(StringComparer.Ordinal);
        Uri? baseUrl = null;
        int? embeddingDimensions = null;
        ProviderUseFor? useFor = null;
        foreach (var field in fields)
        {
            if (!supplied.TryGetValue(field.Key, out var raw)
                || raw.ValueKind == JsonValueKind.Null)
            {
                if (field.Required)
                    return Fail($"Provider configuration field '{field.Label}' is required.", out normalized, out error);
                continue;
            }

            object value;
            switch (field.Type)
            {
                case ProviderConfigurationFieldType.String:
                    {
                        if (!ConfigurationJson.TryReadString(raw, out var text))
                            return InvalidField(field, out normalized, out error);
                        if (string.IsNullOrWhiteSpace(text) || text != text.Trim()
                            || text.Length > (field.MaximumLength ?? 4_096))
                            return InvalidField(field, out normalized, out error);
                        value = text;
                        break;
                    }
                case ProviderConfigurationFieldType.HttpUrl:
                    {
                        if (!ConfigurationJson.TryReadString(raw, out var text)
                            || !ProviderConfig.TryNormalizeBaseUrl(text, out var uri)
                            || uri!.AbsoluteUri.Length
                                > (field.MaximumLength ?? ProviderConfig.MaxBaseUrlLength))
                            return InvalidField(field, out normalized, out error);
                        // Harness appends /v1/... itself, so a base ending in /v1 reaches /v1/v1/... and every
                        // request fails. TensorFold alone accepts it: its routes split at /v1 (TensorFoldEndpoint).
                        if (field.Projection == ProviderConfigurationProjection.BaseUrl
                            && descriptor.Type != ProviderTypes.TensorFold
                            && uri.AbsolutePath.EndsWith("/v1/", StringComparison.OrdinalIgnoreCase))
                            return Fail(BaseUrlEndsInVersionError, out normalized, out error);
                        value = uri.AbsoluteUri;
                        if (field.Projection == ProviderConfigurationProjection.BaseUrl) baseUrl = uri;
                        break;
                    }
                case ProviderConfigurationFieldType.Integer:
                    {
                        if (raw.ValueKind != JsonValueKind.Number || !raw.TryGetInt32(out var integer)
                            || integer < (field.Minimum ?? int.MinValue)
                            || integer > (field.Maximum ?? int.MaxValue))
                            return InvalidField(field, out normalized, out error);
                        value = integer;
                        if (field.Projection == ProviderConfigurationProjection.EmbeddingDimensions)
                            embeddingDimensions = integer;
                        break;
                    }
                case ProviderConfigurationFieldType.Boolean:
                    if (raw.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                        return InvalidField(field, out normalized, out error);
                    value = raw.GetBoolean();
                    break;
                case ProviderConfigurationFieldType.Choice:
                    {
                        if (!ConfigurationJson.TryReadString(raw, out var text)
                            || !field.Options!.Any(option => option.Value == text))
                            return InvalidField(field, out normalized, out error);
                        value = text;
                        if (field.Projection == ProviderConfigurationProjection.UseFor)
                            useFor = ProviderUsage.TryParse(text, out var parsed) ? parsed
                                : throw new InvalidOperationException("Use for options are out of step with ProviderUsage.");
                        break;
                    }
                default:
                    throw new InvalidOperationException("Unknown provider configuration field type.");
            }
            canonical.Add(field.Key, value);
        }

        // Use for is always stored where the type offers it. A configuration that does not choose keeps an update's
        // current setting, so a client unaware of it never reroutes work; a new provider gets the rule the backfill gives a
        // provider nothing references yet (ProviderUsage.DefaultFor).
        if (useFor is null && fields.FirstOrDefault(field => field.Projection == ProviderConfigurationProjection.UseFor) is { } useForField)
        {
            useFor = currentUseFor ?? ProviderUsage.DefaultFor(embeddingDimensions);
            canonical.Add(useForField.Key, ProviderUsage.Value(useFor.Value));
        }

        if (descriptor.Type is ProviderTypes.Vllm or ProviderTypes.LlamaCpp or ProviderTypes.TensorFold
            && !ThinkingControlDiscovery.ValidateConfiguration(JsonSerializer.SerializeToElement(canonical), out var thinkingError))
            return Fail(thinkingError!, out normalized, out error);
        if (fields.Any(field => field.Key == EmbeddingTaskFormats.QueryKey)
            && !EmbeddingTaskFormats.Validate(JsonSerializer.SerializeToElement(canonical), out var formatError))
            return Fail(formatError!, out normalized, out error);
        var json = JsonSerializer.Serialize(canonical);
        if (!ConfigurationJson.FitsFlatJsonb(json, canonical.Count, MaxSerializedBytes))
            return Fail("Provider configuration exceeded its size limit.", out normalized, out error);
        normalized = new(json, baseUrl, embeddingDimensions, useFor ?? ProviderUseFor.Both);
        error = null;
        return true;
    }

    internal const string BaseUrlEndsInVersionError = "Base URL: enter the server address without /v1; Harness adds it.";

    internal static JsonElement LegacyConfiguration(
        ProviderPluginDescriptor descriptor,
        string? baseUrl,
        int? embeddingDimensions)
    {
        var values = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var field in descriptor.ConfigurationFields)
        {
            if (field.Projection == ProviderConfigurationProjection.BaseUrl
                && !string.IsNullOrWhiteSpace(baseUrl)) values[field.Key] = baseUrl;
            if (field.Projection == ProviderConfigurationProjection.EmbeddingDimensions
                && embeddingDimensions is not null) values[field.Key] = embeddingDimensions;
        }
        return JsonSerializer.SerializeToElement(values);
    }

    internal static JsonElement Parse(string json) =>
        ConfigurationJson.ParseObject(json, MaxSerializedBytes, "Stored provider configuration is invalid.");

    internal static void ValidateDescriptor(ProviderPluginDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor.ConfigurationFields);
        if (descriptor.ConfigurationFields.Count > 100)
            throw new InvalidOperationException(
                $"Provider plugin '{descriptor.Type}' exceeded the configuration-field limit.");
        var keys = new HashSet<string>(StringComparer.Ordinal);
        var projections = new HashSet<ProviderConfigurationProjection>();
        foreach (var field in descriptor.ConfigurationFields)
        {
            ArgumentNullException.ThrowIfNull(field);
            if (!Enum.IsDefined(field.Type) || !Enum.IsDefined(field.Projection))
                throw new InvalidOperationException(
                    $"Provider plugin '{descriptor.Type}' has an unknown configuration field kind or projection.");
            if (!ConfigurationKey().IsMatch(field.Key) || !keys.Add(field.Key))
                throw new InvalidOperationException(
                    $"Provider plugin '{descriptor.Type}' has an invalid or duplicate configuration key.");
            if (string.IsNullOrWhiteSpace(field.Label) || field.Label != field.Label.Trim()
                || field.Label.Length > 100
                || field.HelpText is { } helpText
                    && (string.IsNullOrWhiteSpace(helpText)
                        || helpText != helpText.Trim()
                        || helpText.Length > 500))
                throw new InvalidOperationException(
                    $"Provider plugin '{descriptor.Type}' has invalid configuration presentation metadata.");
            if (field.Type == ProviderConfigurationFieldType.String)
            {
                if (field.Minimum is not null || field.Maximum is not null
                    || field.MaximumLength is <= 0 or > 65_536)
                    throw new InvalidOperationException(
                        $"Provider plugin '{descriptor.Type}' has invalid string configuration bounds.");
            }
            else if (field.Type == ProviderConfigurationFieldType.HttpUrl)
            {
                if (field.Minimum is not null || field.Maximum is not null
                    || field.MaximumLength is <= 0 or > ProviderConfig.MaxBaseUrlLength)
                    throw new InvalidOperationException(
                        $"Provider plugin '{descriptor.Type}' has invalid URL configuration bounds.");
            }
            else if (field.Type == ProviderConfigurationFieldType.Integer)
            {
                if (field.MaximumLength is not null
                    || field.Minimum is int minimum && field.Maximum is int maximum && minimum > maximum)
                    throw new InvalidOperationException(
                        $"Provider plugin '{descriptor.Type}' has invalid integer configuration bounds.");
            }
            else if (field.Minimum is not null || field.Maximum is not null || field.MaximumLength is not null)
            {
                throw new InvalidOperationException(
                    $"Provider plugin '{descriptor.Type}' has invalid {(field.Type == ProviderConfigurationFieldType.Choice ? "choice" : "boolean")} configuration bounds.");
            }
            if ((field.Type == ProviderConfigurationFieldType.Choice) != (field.Options is not null)
                || field.Options is { } options
                    && (options.Count is 0 or > 20
                        || options.Any(option => option is null || !ConfigurationKey().IsMatch(option.Value)
                            || string.IsNullOrWhiteSpace(option.Label) || option.Label != option.Label.Trim() || option.Label.Length > 100)
                        || options.Select(option => option.Value).Distinct(StringComparer.Ordinal).Count() != options.Count))
                throw new InvalidOperationException(
                    $"Provider plugin '{descriptor.Type}' has invalid configuration choices.");

            if (field.Projection != ProviderConfigurationProjection.None
                && !projections.Add(field.Projection))
                throw new InvalidOperationException(
                    $"Provider plugin '{descriptor.Type}' repeated a configuration projection.");
            if (field.Projection == ProviderConfigurationProjection.BaseUrl
                && field.Type != ProviderConfigurationFieldType.HttpUrl
                || field.Projection == ProviderConfigurationProjection.EmbeddingDimensions
                && field.Type != ProviderConfigurationFieldType.Integer
                || field.Projection == ProviderConfigurationProjection.UseFor
                && (field.Type != ProviderConfigurationFieldType.Choice || field.Key != ProviderUsage.ConfigurationKey || field.Required
                    || !field.Options!.Select(option => option.Value).Order(StringComparer.Ordinal)
                        .SequenceEqual(ProviderUsage.FieldFor(descriptor).Options!.Select(option => option.Value).Order(StringComparer.Ordinal))))
                throw new InvalidOperationException(
                    $"Provider plugin '{descriptor.Type}' has an incompatible configuration projection.");
        }

        if (projections.Contains(ProviderConfigurationProjection.EmbeddingDimensions)
            && !descriptor.Supports(ProviderCapabilities.Embeddings))
            throw new InvalidOperationException(
                $"Provider plugin '{descriptor.Type}' cannot configure embedding dimensions without Embeddings.");
        // The owner's rule: exactly the types serving both families let a provider choose between them.
        if (projections.Contains(ProviderConfigurationProjection.UseFor) != descriptor.OffersUseFor)
            throw new InvalidOperationException(
                $"Provider plugin '{descriptor.Type}' must offer Use for exactly when it serves conversations and embeddings.");
    }

    private static bool InvalidField(
        ProviderConfigurationFieldDescriptor field,
        out NormalizedProviderConfiguration? normalized,
        out string? error) =>
        Fail($"Provider configuration field '{field.Label}' is invalid: {Expectation(field)}.", out normalized, out error);

    // What the field accepts, so the refusal says how to correct the value.
    private static string Expectation(ProviderConfigurationFieldDescriptor field) => field.Type switch
    {
        ProviderConfigurationFieldType.String =>
            $"enter 1 to {field.MaximumLength ?? 4_096} characters without leading or trailing spaces",
        ProviderConfigurationFieldType.HttpUrl =>
            $"enter an absolute http or https URL of at most {field.MaximumLength ?? ProviderConfig.MaxBaseUrlLength} characters without credentials, query or fragment",
        ProviderConfigurationFieldType.Integer => (field.Minimum, field.Maximum) switch
        {
            ({ } minimum, { } maximum) => $"enter a whole number from {minimum} to {maximum}",
            ({ } minimum, null) => $"enter a whole number of at least {minimum}",
            (null, { } maximum) => $"enter a whole number of at most {maximum}",
            _ => "enter a whole number"
        },
        ProviderConfigurationFieldType.Boolean => "send true or false",
        ProviderConfigurationFieldType.Choice =>
            $"choose one of {string.Join(", ", field.Options!.Select(option => option.Value))}",
        _ => throw new InvalidOperationException("Unknown provider configuration field type.")
    };

    private static bool Fail(
        string message,
        out NormalizedProviderConfiguration? normalized,
        out string? error)
    {
        normalized = null;
        error = message;
        return false;
    }

    [GeneratedRegex("^[a-z][A-Za-z0-9]{0,99}\\z", RegexOptions.CultureInvariant)]
    private static partial Regex ConfigurationKey();
}
