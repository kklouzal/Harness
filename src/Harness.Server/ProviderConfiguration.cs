using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

internal sealed record NormalizedProviderConfiguration(
    string Json,
    Uri? BaseUrl,
    int? EmbeddingDimensions);

internal static partial class ProviderConfiguration
{
    internal const int MaxSerializedBytes = 65_536;

    internal static bool TryNormalize(
        ProviderPluginDescriptor descriptor,
        JsonElement? configuration,
        out NormalizedProviderConfiguration? normalized,
        out string? error)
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
                if (!supplied.TryAdd(property.Name, property.Value.Clone()))
                    return Fail($"Provider configuration repeated field '{property.Name}'.", out normalized, out error);
            }
        }

        var known = fields.Select(field => field.Key).ToHashSet(StringComparer.Ordinal);
        var unknown = supplied.Keys.FirstOrDefault(key => !known.Contains(key));
        if (unknown is not null)
            return Fail($"Provider configuration field '{unknown}' is not supported by this plugin.", out normalized, out error);

        var canonical = new Dictionary<string, object?>(StringComparer.Ordinal);
        Uri? baseUrl = null;
        int? embeddingDimensions = null;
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
                        if (raw.ValueKind != JsonValueKind.String)
                            return InvalidField(field, out normalized, out error);
                        var text = raw.GetString()!;
                        if (string.IsNullOrWhiteSpace(text) || !TextBounds.IsPersistable(text) || text != text.Trim()
                            || text.Length > (field.MaximumLength ?? 4_096))
                            return InvalidField(field, out normalized, out error);
                        value = text;
                        break;
                    }
                case ProviderConfigurationFieldType.HttpUrl:
                    {
                        if (raw.ValueKind != JsonValueKind.String
                            || !ProviderConfig.TryNormalizeBaseUrl(raw.GetString(), out var uri)
                            || uri!.AbsoluteUri.Length
                                > (field.MaximumLength ?? ProviderConfig.MaxBaseUrlLength))
                            return InvalidField(field, out normalized, out error);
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
                default:
                    throw new InvalidOperationException("Unknown provider configuration field type.");
            }
            canonical.Add(field.Key, value);
        }

        var json = JsonSerializer.Serialize(canonical);
        // PostgreSQL's jsonb text form inserts one space after every colon and
        // comma. Account for that canonical storage form before the database
        // constraint sees the value.
        var jsonbFormattingBytes = canonical.Count == 0 ? 0 : checked(canonical.Count * 2 - 1);
        if (Encoding.UTF8.GetByteCount(json) + jsonbFormattingBytes > MaxSerializedBytes)
            return Fail("Provider configuration exceeded its size limit.", out normalized, out error);
        normalized = new(json, baseUrl, embeddingDimensions);
        error = null;
        return true;
    }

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

    internal static JsonElement Parse(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions
            {
                MaxDepth = 16,
                AllowTrailingCommas = false,
                CommentHandling = JsonCommentHandling.Disallow
            });
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || Encoding.UTF8.GetByteCount(json) > MaxSerializedBytes)
                throw new InvalidOperationException("Stored provider configuration is invalid.");
            return document.RootElement.Clone();
        }
        catch (JsonException exception)
        {
            throw new InvalidOperationException("Stored provider configuration is invalid.", exception);
        }
    }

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
                    $"Provider plugin '{descriptor.Type}' has invalid boolean configuration bounds.");
            }

            if (field.Projection != ProviderConfigurationProjection.None
                && !projections.Add(field.Projection))
                throw new InvalidOperationException(
                    $"Provider plugin '{descriptor.Type}' repeated a configuration projection.");
            if (field.Projection == ProviderConfigurationProjection.BaseUrl
                && field.Type != ProviderConfigurationFieldType.HttpUrl
                || field.Projection == ProviderConfigurationProjection.EmbeddingDimensions
                && field.Type != ProviderConfigurationFieldType.Integer)
                throw new InvalidOperationException(
                    $"Provider plugin '{descriptor.Type}' has an incompatible configuration projection.");
        }

        if (projections.Contains(ProviderConfigurationProjection.EmbeddingDimensions)
            && !descriptor.Supports(ProviderCapabilities.Embeddings))
            throw new InvalidOperationException(
                $"Provider plugin '{descriptor.Type}' cannot configure embedding dimensions without Embeddings.");
    }

    private static bool InvalidField(
        ProviderConfigurationFieldDescriptor field,
        out NormalizedProviderConfiguration? normalized,
        out string? error) =>
        Fail($"Provider configuration field '{field.Label}' is invalid.", out normalized, out error);

    private static bool Fail(
        string message,
        out NormalizedProviderConfiguration? normalized,
        out string? error)
    {
        normalized = null;
        error = message;
        return false;
    }

    [GeneratedRegex("^[a-z][A-Za-z0-9]{0,99}$", RegexOptions.CultureInvariant)]
    private static partial Regex ConfigurationKey();
}
