using System.Text;
using System.Text.Json;

// The provider and channel stores use the same bounded object representation.
// Descriptor validation, secret handling and caller-facing messages remain in
// their own domain; this helper only owns the common stored JSON mechanics.
internal static class ConfigurationJson
{
    internal static JsonElement ParseObject(string json, int maximumBytes, string invalidMessage)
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
                || Encoding.UTF8.GetByteCount(json) > maximumBytes)
                throw new InvalidOperationException(invalidMessage);
            return document.RootElement.Clone();
        }
        catch (JsonException exception)
        {
            throw new InvalidOperationException(invalidMessage, exception);
        }
    }

    // Normalized configuration is a flat object of primitive values. jsonb
    // text adds a space after each colon/comma; retain that existing allowance.
    internal static bool FitsFlatJsonb(string json, int propertyCount, int maximumBytes)
    {
        var formattingBytes = propertyCount == 0 ? 0 : checked(propertyCount * 2 - 1);
        return Encoding.UTF8.GetByteCount(json) + formattingBytes <= maximumBytes;
    }
}
