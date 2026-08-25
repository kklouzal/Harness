using System.Text.Json.Serialization;

internal static class CodexAppServerProtocol
{
    internal const string InitializeMethod = "initialize";
    internal const string InitializedMethod = "initialized";

    internal sealed record ClientInfo(
        [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("version")] string Version,
        [property: JsonPropertyName("title"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Title = null);

    internal sealed record InitializeParams(
        [property: JsonPropertyName("clientInfo")] ClientInfo ClientInfo,
        [property: JsonPropertyName("capabilities"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        InitializeCapabilities? Capabilities = null);

    internal sealed record InitializeCapabilities(
        [property: JsonPropertyName("experimentalApi"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        bool ExperimentalApi = false);

    internal sealed record InitializeResponse(
        [property: JsonPropertyName("userAgent")] string UserAgent,
        [property: JsonPropertyName("platformFamily")] string PlatformFamily,
        [property: JsonPropertyName("platformOs")] string PlatformOs,
        [property: JsonPropertyName("codexHome")] string CodexHome);
}
