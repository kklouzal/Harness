using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

public sealed class ChannelNameCueReferenceTests
{
    [Fact]
    public void NameCuesMatchTheHistoricalReference()
    {
        using var json = JsonDocument.Parse(File.ReadAllBytes(
            Path.Combine(AppContext.BaseDirectory, "Fixtures", "channel-name-cues.json")));
        foreach (var sample in json.RootElement.EnumerateArray())
        {
            var name = sample.GetProperty("name").GetString()!;
            var text = sample.GetProperty("text").GetString()!;
            var use = sample.GetProperty("use").GetString();
            Assert.Equal(use, ChannelNameCueRules.NameUse(name, text));
        }
    }
}
