using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

public sealed class ModelInputJsonTests
{
    [Fact]
    public void PreservesReadableExecutableAndUnicodeEvidenceWithoutChangingJsonValues()
    {
        const string source = "text.removeprefix('\\ufeff'); x < 3 && y > 0; résumé 中文 \"quoted\"\n";
        var payload = ModelInputJson.Serialize(new { Content = source, Missing = (string?)null });
        using var parsed = JsonDocument.Parse(payload);
        Assert.Equal(source, parsed.RootElement.GetProperty("Content").GetString());
        Assert.Equal(JsonValueKind.Null, parsed.RootElement.GetProperty("Missing").ValueKind);
        Assert.Contains("removeprefix('\\\\ufeff')", payload);
        Assert.Contains("résumé 中文", payload);
        Assert.Contains("x < 3 && y > 0", payload);
        Assert.DoesNotContain("\\u0027", payload);
        Assert.True(payload.Length < JsonSerializer.Serialize(new { Content = source, Missing = (string?)null }).Length);
    }
}
