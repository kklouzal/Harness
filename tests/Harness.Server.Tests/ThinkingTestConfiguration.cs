using System.Text.Json.Nodes;

namespace Harness.Server.Tests;

internal static class ThinkingTestConfiguration
{
    // Transport/compaction fixtures explicitly configure the control so their fake
    // endpoints need not implement unrelated capability discovery. Discovery has
    // its own protocol and concurrency tests.
    internal const string Boolean = """{"thinkingKeyword":"enable_thinking","thinkingOnValue":"true","thinkingOffValue":"false"}""";
    internal static string WithBooleanControl(string configuration)
    {
        var values = JsonNode.Parse(configuration)!.AsObject();
        if (!values.ContainsKey("thinkingKeyword"))
        {
            values["thinkingKeyword"] = "enable_thinking";
            values["thinkingOnValue"] = "true";
            values["thinkingOffValue"] = "false";
        }
        return values.ToJsonString();
    }
}
