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

    internal static string Serialize<T>(T value) => JsonSerializer.Serialize(value, Options);
}
