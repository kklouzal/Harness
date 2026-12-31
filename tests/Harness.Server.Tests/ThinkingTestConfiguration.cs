using System.Text.Json.Nodes;

namespace Harness.Server.Tests;

internal static class ThinkingTestConfiguration
{
    // Transport/compaction fixtures explicitly configure the control so their fake
    // endpoints need not implement unrelated capability discovery. Discovery has
    // its own protocol and concurrency tests.
    internal const string Boolean = """{"thinkingKeyword":"enable_thinking","thinkingOnValue":"true","thinkingOffValue":"false"}""";
    // Used only by transport fixtures that implement ordinary HF preparation.
    internal static string QualifiedVllm(string configuration = Boolean)
    {
        var values = JsonNode.Parse(configuration)!.AsObject();
        values["vllmRenderer"] = "hf";
        return values.ToJsonString();
    }
    // Transport oracles isolate the optional model-profile endpoint. Its
    // unavailable response is explicit; discovery and integration tests use
    // their own real metadata fixtures rather than this helper.
    internal static ThinkingControlDiscovery UnavailableMetadata() => new(new MetadataFactory());

    private sealed class MetadataFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new MetadataHandler());
    }

    private sealed class MetadataHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var path = request.RequestUri?.AbsolutePath;
            if (!(request.Method == HttpMethod.Get && path?.Split('/')[^1] is "props" or "tokenizer_info")
                && !(request.Method == HttpMethod.Post && path?.EndsWith("/tokenize", StringComparison.Ordinal) == true))
                throw new InvalidOperationException("The isolated metadata fixture received an unexpected protocol request.");
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.NotFound));
        }
    }

    internal static string WithBooleanControl(string configuration)
    {
        var values = JsonNode.Parse(configuration)!.AsObject();
        // As it is stored: a conversation's context windows are named by this text (SkillContextSession.WindowKey).
        if (values.ContainsKey("thinkingKeyword")) return configuration;
        values["thinkingKeyword"] = "enable_thinking";
        values["thinkingOnValue"] = "true";
        values["thinkingOffValue"] = "false";
        return values.ToJsonString();
    }
}
