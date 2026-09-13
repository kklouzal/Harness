using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Text.Json;

// The provider and channel stores use the same bounded object representation.
// Descriptor validation, secret handling and caller-facing messages remain in
// their own domain; this helper only owns the common stored JSON mechanics.
internal static class ConfigurationJson
{
    // Decoding escaped JSON can fail after JsonDocument.Parse succeeds. Catch
    // only that primitive boundary; a disposed document remains a caller bug.
    // Accepted bytes are never trimmed, repaired, or quoted in a diagnostic.
    internal static bool TryReadString(JsonElement value, [NotNullWhen(true)] out string? text)
    {
        text = null;
        if (value.ValueKind != JsonValueKind.String) return false;
        try { text = value.GetString(); }
        catch (InvalidOperationException error) when (error is not ObjectDisposedException) { return false; }
        if (text is not null && TextBounds.IsPersistable(text)) return true;
        text = null;
        return false;
    }

    internal static bool TryReadPropertyName(JsonProperty property, [NotNullWhen(true)] out string? name)
    {
        name = null;
        try { name = property.Name; }
        catch (InvalidOperationException error) when (error is not ObjectDisposedException) { return false; }
        if (name is not null && TextBounds.IsPersistable(name)) return true;
        name = null;
        return false;
    }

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
