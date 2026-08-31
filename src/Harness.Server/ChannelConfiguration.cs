using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

internal sealed record NormalizedChannelConfiguration(string Json);

internal static partial class ChannelConfiguration
{
    internal const int MaxSerializedBytes = 65_536;

    internal static bool TryNormalizePublic(
        ChannelPluginDescriptor descriptor,
        JsonElement? configuration,
        out NormalizedChannelConfiguration? normalized,
        out string? error)
    {
        if (!TryReadObject(configuration, "Channel configuration", out var supplied,
                out error))
        {
            normalized = null;
            return false;
        }

        var publicFields = descriptor.ConfigurationFields
            .Where(field => field.Type != ChannelConfigurationFieldType.Secret).ToArray();
        var secretKeys = descriptor.ConfigurationFields
            .Where(field => field.Type == ChannelConfigurationFieldType.Secret)
            .Select(field => field.Key).ToHashSet(StringComparer.Ordinal);
        var secret = supplied!.Keys.FirstOrDefault(secretKeys.Contains);
        if (secret is not null)
            return Fail(
                $"Channel credential field '{secret}' must use the write-only authentication endpoint.",
                out normalized, out error);
        if (!TryNormalizeFields(publicFields, supplied, "configuration", out var canonical,
                out error))
        {
            normalized = null;
            return false;
        }
        var json = JsonSerializer.Serialize(canonical);
        if (!FitsJsonb(json, canonical!.Count))
            return Fail("Channel configuration exceeded its size limit.",
                out normalized, out error);
        normalized = new(json);
        error = null;
        return true;
    }

    internal static bool TryNormalizeCredentials(
        ChannelPluginDescriptor descriptor,
        JsonElement? credentials,
        out IReadOnlyDictionary<string, string>? normalized,
        out string? error)
    {
        if (!TryReadObject(credentials, "Channel credentials", out var supplied, out error))
        {
            normalized = null;
            return false;
        }
        var fields = descriptor.ConfigurationFields
            .Where(field => field.Type == ChannelConfigurationFieldType.Secret).ToArray();
        var publicKeys = descriptor.ConfigurationFields
            .Where(field => field.Type != ChannelConfigurationFieldType.Secret)
            .Select(field => field.Key).ToHashSet(StringComparer.Ordinal);
        var publicKey = supplied!.Keys.FirstOrDefault(publicKeys.Contains);
        if (publicKey is not null)
            return Fail(
                $"Channel configuration field '{publicKey}' is not a credential.",
                out normalized, out error);

        var known = fields.Select(field => field.Key).ToHashSet(StringComparer.Ordinal);
        var unknown = supplied.Keys.FirstOrDefault(key => !known.Contains(key));
        if (unknown is not null)
            return Fail($"Channel credential field '{unknown}' is not supported by this plugin.",
                out normalized, out error);

        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var field in fields)
        {
            if (!supplied.TryGetValue(field.Key, out var raw)
                || raw.ValueKind == JsonValueKind.Null)
            {
                if (field.Required)
                    return Fail($"Channel credential field '{field.Label}' is required.",
                        out normalized, out error);
                continue;
            }
            if (raw.ValueKind != JsonValueKind.String)
                return InvalidCredential(field, out normalized, out error);
            var text = raw.GetString()!;
            if (string.IsNullOrWhiteSpace(text)
                || text.Length > (field.MaximumLength ?? 4_096))
                return InvalidCredential(field, out normalized, out error);
            values.Add(field.Key, text);
        }
        if (values.Count == 0)
            return Fail("At least one channel credential is required.",
                out normalized, out error);
        normalized = new System.Collections.ObjectModel.ReadOnlyDictionary<string, string>(values);
        error = null;
        return true;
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
                throw new InvalidOperationException("Stored channel configuration is invalid.");
            return document.RootElement.Clone();
        }
        catch (JsonException exception)
        {
            throw new InvalidOperationException(
                "Stored channel configuration is invalid.", exception);
        }
    }

    internal static void ValidateDescriptor(ChannelPluginDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor.ConfigurationFields);
        if (descriptor.ConfigurationFields.Count > 100)
            throw new InvalidOperationException(
                $"Channel plugin '{descriptor.Type}' exceeded the configuration-field limit.");

        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in descriptor.ConfigurationFields)
        {
            ArgumentNullException.ThrowIfNull(field);
            if (!Enum.IsDefined(field.Type))
                throw new InvalidOperationException(
                    $"Channel plugin '{descriptor.Type}' has an unknown configuration field kind.");
            if (!ConfigurationKey().IsMatch(field.Key) || !keys.Add(field.Key))
                throw new InvalidOperationException(
                    $"Channel plugin '{descriptor.Type}' has an invalid or duplicate configuration key.");
            if (string.IsNullOrWhiteSpace(field.Label)
                || field.Label != field.Label.Trim()
                || field.Label.Length > 100
                || field.HelpText is { } helpText
                    && (string.IsNullOrWhiteSpace(helpText)
                        || helpText != helpText.Trim()
                        || helpText.Length > 500))
                throw new InvalidOperationException(
                    $"Channel plugin '{descriptor.Type}' has invalid configuration presentation metadata.");

            switch (field.Type)
            {
                case ChannelConfigurationFieldType.String:
                case ChannelConfigurationFieldType.Secret:
                    if (field.Minimum is not null || field.Maximum is not null
                        || field.MaximumLength is <= 0 or > 65_536)
                        throw new InvalidOperationException(
                            $"Channel plugin '{descriptor.Type}' has invalid text configuration bounds.");
                    break;
                case ChannelConfigurationFieldType.HttpUrl:
                    if (field.Minimum is not null || field.Maximum is not null
                        || field.MaximumLength is <= 0 or > 2_048)
                        throw new InvalidOperationException(
                            $"Channel plugin '{descriptor.Type}' has invalid URL configuration bounds.");
                    break;
                case ChannelConfigurationFieldType.Integer:
                    if (field.MaximumLength is not null
                        || field.Minimum is int minimum
                            && field.Maximum is int maximum
                            && minimum > maximum)
                        throw new InvalidOperationException(
                            $"Channel plugin '{descriptor.Type}' has invalid integer configuration bounds.");
                    break;
                case ChannelConfigurationFieldType.Boolean:
                    if (field.Minimum is not null || field.Maximum is not null
                        || field.MaximumLength is not null)
                        throw new InvalidOperationException(
                            $"Channel plugin '{descriptor.Type}' has invalid boolean configuration bounds.");
                    break;
                default:
                    throw new InvalidOperationException(
                        $"Channel plugin '{descriptor.Type}' has an unknown configuration field kind.");
            }
        }
    }

    [GeneratedRegex("^[a-z][A-Za-z0-9]{0,99}$", RegexOptions.CultureInvariant)]
    private static partial Regex ConfigurationKey();

    private static bool TryReadObject(
        JsonElement? value,
        string label,
        out Dictionary<string, JsonElement>? supplied,
        out string? error)
    {
        supplied = new(StringComparer.Ordinal);
        if (value is not { } element
            || element.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            error = null;
            return true;
        }
        if (element.ValueKind != JsonValueKind.Object)
        {
            error = $"{label} must be a JSON object.";
            return false;
        }
        foreach (var property in element.EnumerateObject())
        {
            if (!supplied.TryAdd(property.Name, property.Value.Clone()))
            {
                error = $"{label} repeated field '{property.Name}'.";
                return false;
            }
        }
        error = null;
        return true;
    }

    private static bool TryNormalizeFields(
        IReadOnlyList<ChannelConfigurationFieldDescriptor> fields,
        Dictionary<string, JsonElement> supplied,
        string fieldKind,
        out Dictionary<string, object?>? normalized,
        out string? error)
    {
        var known = fields.Select(field => field.Key).ToHashSet(StringComparer.Ordinal);
        var unknown = supplied.Keys.FirstOrDefault(key => !known.Contains(key));
        if (unknown is not null)
        {
            normalized = null;
            error = $"Channel {fieldKind} field '{unknown}' is not supported by this plugin.";
            return false;
        }

        normalized = new(StringComparer.Ordinal);
        foreach (var field in fields)
        {
            if (!supplied.TryGetValue(field.Key, out var raw)
                || raw.ValueKind == JsonValueKind.Null)
            {
                if (field.Required)
                {
                    normalized = null;
                    error = $"Channel {fieldKind} field '{field.Label}' is required.";
                    return false;
                }
                continue;
            }

            object value;
            switch (field.Type)
            {
                case ChannelConfigurationFieldType.String:
                    if (raw.ValueKind != JsonValueKind.String
                        || string.IsNullOrWhiteSpace(raw.GetString())
                        || raw.GetString() != raw.GetString()!.Trim()
                        || raw.GetString()!.Length > (field.MaximumLength ?? 4_096))
                        return InvalidField(field, out normalized, out error);
                    value = raw.GetString()!;
                    break;
                case ChannelConfigurationFieldType.HttpUrl:
                    if (raw.ValueKind != JsonValueKind.String
                        || !Uri.TryCreate(raw.GetString(), UriKind.Absolute, out var uri)
                        || uri.Scheme != Uri.UriSchemeHttp
                        && uri.Scheme != Uri.UriSchemeHttps
                        || !string.IsNullOrEmpty(uri.UserInfo)
                        || !string.IsNullOrEmpty(uri.Query)
                        || !string.IsNullOrEmpty(uri.Fragment)
                        || uri.AbsoluteUri.Length > (field.MaximumLength ?? 2_048))
                        return InvalidField(field, out normalized, out error);
                    value = uri.AbsoluteUri;
                    break;
                case ChannelConfigurationFieldType.Integer:
                    if (raw.ValueKind != JsonValueKind.Number
                        || !raw.TryGetInt32(out var integer)
                        || integer < (field.Minimum ?? int.MinValue)
                        || integer > (field.Maximum ?? int.MaxValue))
                        return InvalidField(field, out normalized, out error);
                    value = integer;
                    break;
                case ChannelConfigurationFieldType.Boolean:
                    if (raw.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                        return InvalidField(field, out normalized, out error);
                    value = raw.GetBoolean();
                    break;
                default:
                    throw new InvalidOperationException(
                        "Secret fields cannot be stored as public channel configuration.");
            }
            normalized.Add(field.Key, value);
        }
        error = null;
        return true;
    }

    private static bool FitsJsonb(string json, int fieldCount)
    {
        var jsonbFormattingBytes = fieldCount == 0 ? 0 : checked(fieldCount * 2 - 1);
        return Encoding.UTF8.GetByteCount(json) + jsonbFormattingBytes <= MaxSerializedBytes;
    }

    private static bool InvalidField(
        ChannelConfigurationFieldDescriptor field,
        out Dictionary<string, object?>? normalized,
        out string? error)
    {
        normalized = null;
        error = $"Channel configuration field '{field.Label}' is invalid.";
        return false;
    }

    private static bool InvalidCredential(
        ChannelConfigurationFieldDescriptor field,
        out IReadOnlyDictionary<string, string>? normalized,
        out string? error)
    {
        normalized = null;
        error = $"Channel credential field '{field.Label}' is invalid.";
        return false;
    }

    private static bool Fail<T>(
        string message,
        out T? value,
        out string? error)
    {
        value = default;
        error = message;
        return false;
    }
}
