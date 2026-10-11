using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

public sealed partial class CodexAppServerClientTests
{
    private static CodexAppServerProtocol.Model DefaultModel(
        string id, string effort = "low", string? name = null) =>
        new(id, name ?? id, null, null, null, id, "Fixture model", null, false,
            new[] { "none", "low", "medium", "high", "xhigh", "max", "ultra" }
                .Select(value => new CodexAppServerProtocol.ReasoningEffortOption(value, "Fixture effort")).ToArray(),
            effort, ["text", "image"], false, null, [], [], null, false);

    private sealed partial class FakeProcess
    {
        internal bool AutomaticDefaults { get; set; }
        private readonly HashSet<string> _defaultModels = new(StringComparer.Ordinal);

        internal object WithNativeThreadModel(JsonDocument request, object result)
        {
            if (!AutomaticDefaults
                || !request.RootElement.TryGetProperty("method", out var method)
                || method.GetString() is not ("thread/start" or "thread/resume")) return result;
            var fields = JsonSerializer.SerializeToElement(result).EnumerateObject()
                .ToDictionary(property => property.Name, property => property.Value.Clone());
            if (!fields.TryGetValue("model", out var model))
            {
                var parameters = request.RootElement.GetProperty("params");
                var name = parameters.TryGetProperty("model", out var asked)
                    && asked.ValueKind == JsonValueKind.String ? asked.GetString()! : "fixture-model";
                model = fields["model"] = JsonSerializer.SerializeToElement(name);
            }
            _defaultModels.Add(model.GetString()!);
            var requestParameters = request.RootElement.GetProperty("params");
            if (!fields.ContainsKey("cwd"))
            {
                var cwd = requestParameters.TryGetProperty("cwd", out var askedCwd)
                    && askedCwd.ValueKind == JsonValueKind.String ? askedCwd.GetString()! : "/fixture/workspace";
                fields["cwd"] = JsonSerializer.SerializeToElement(cwd);
            }
            if (requestParameters.TryGetProperty("model", out var selected)
                && selected.ValueKind == JsonValueKind.String)
                _defaultModels.Add(selected.GetString()!);
            return fields;
        }

        private async Task<bool> ReplyAutomaticDefaultAsync(JsonDocument message)
        {
            if (!AutomaticDefaults || !message.RootElement.TryGetProperty("method", out var method)) return false;
            switch (method.GetString())
            {
                case "config/read":
                    Assert.False(message.RootElement.GetProperty("params").GetProperty("includeLayers").GetBoolean());
                    Assert.True(Path.IsPathFullyQualified(
                        message.RootElement.GetProperty("params").GetProperty("cwd").GetString()!));
                    await ReplyAsync(this, message, new
                    {
                        config = new { model_reasoning_effort = (string?)null },
                        origins = new { }
                    });
                    return true;
                case "model/list":
                    var parameters = message.RootElement.GetProperty("params");
                    Assert.True(parameters.GetProperty("includeHidden").GetBoolean());
                    Assert.InRange(parameters.GetProperty("limit").GetUInt32(), 1U, 1_000U);
                    Assert.False(parameters.TryGetProperty("cursor", out _));
                    Assert.NotEmpty(_defaultModels);
                    await ReplyAsync(this, message, new
                    {
                        data = _defaultModels.Order(StringComparer.Ordinal).Select(id => DefaultModel(id)).ToArray(),
                        nextCursor = (string?)null
                    });
                    return true;
                default:
                    return false;
            }
        }
    }
}
