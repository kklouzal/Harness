using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

public sealed class ProviderFunctionSchemaTests
{
    [Fact]
    public void LowersOnlySchemaLengthAssertionsAndPreservesCanonicalInputAndLiteralData()
    {
        using var document = JsonDocument.Parse("""
            {"type":"object","properties":{"maxLength":{"type":"string","minLength":1,"maxLength":20,"description":"Exact source."},"nested":{"anyOf":[{"type":"null"},{"type":"array","items":{"type":"string","maxLength":100}}]},"literal":{"const":{"minLength":7,"maxLength":9}},"choice":{"enum":[{"maxLength":8}]}},"required":["maxLength"],"additionalProperties":false}
            """);
        var function = ProviderFunctionSchema.Create("test", "Test", document.RootElement);
        var properties = function.Parameters.GetProperty("properties");
        Assert.Equal(20, document.RootElement.GetProperty("properties").GetProperty("maxLength").GetProperty("maxLength").GetInt32());
        var text = properties.GetProperty("maxLength");
        Assert.False(text.TryGetProperty("minLength", out _));
        Assert.False(text.TryGetProperty("maxLength", out _));
        Assert.Equal("Exact source. Length: 1 to 20 Unicode characters.", text.GetProperty("description").GetString());
        Assert.Equal("At most 100 Unicode characters.", properties.GetProperty("nested").GetProperty("anyOf")[1].GetProperty("items").GetProperty("description").GetString());
        Assert.Equal(9, properties.GetProperty("literal").GetProperty("const").GetProperty("maxLength").GetInt32());
        Assert.Equal(8, properties.GetProperty("choice").GetProperty("enum")[0].GetProperty("maxLength").GetInt32());
        Assert.Equal("maxLength", function.Parameters.GetProperty("required")[0].GetString());
        Assert.False(function.Parameters.GetProperty("additionalProperties").GetBoolean());
    }
}
