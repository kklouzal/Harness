using System.Text.Encodings.Web;
using System.Text.Json;

// JSON embedded in model context is not HTML. Keep source code and Unicode readable;
// the surrounding provider request still performs its own JSON serialization.
internal static class ModelInputJson
{
    internal static readonly JsonSerializerOptions Options = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    // A result property that is null says nothing ("error": null), yet it stays in the conversation for every
    // later request. Results written with these options leave such properties out.
    internal static readonly JsonSerializerOptions WithoutNulls = new(Options)
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    // The same omission for results that keep the default (ASCII-escaping) encoder they were always written with.
    internal static readonly JsonSerializerOptions EscapedWithoutNulls = new()
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    internal static string Serialize<T>(T value) => JsonSerializer.Serialize(value, Options);

    internal static string SerializeWithoutNulls<T>(T value) => JsonSerializer.Serialize(value, WithoutNulls);

    // The same omission for a receipt assembled as a JsonObject (its own properties, not nested objects).
    internal static string WithoutNullProperties(System.Text.Json.Nodes.JsonObject receipt)
    {
        foreach (var name in receipt.Where(property => property.Value is null).Select(property => property.Key).ToArray())
            receipt.Remove(name);
        return receipt.ToJsonString(Options);
    }
}
