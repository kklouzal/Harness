using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

/// <summary>Reads named server-sent events from an open response body, passing over other events and comments.</summary>
internal static class SseFrames
{
    /// <summary>The data of the next <paramref name="eventName"/> event, with the names of the events passed over.</summary>
    internal static async Task<(JsonElement Data, IReadOnlyList<string> Skipped)> NextAsync(
        StreamReader reader, string eventName, CancellationToken cancellationToken)
    {
        var skipped = new List<string>();
        string? name = null, data = null;
        while (true)
        {
            var line = await reader.ReadLineAsync(cancellationToken);
            Assert.True(line is not null, $"The stream ended before '{eventName}'; passed over: {string.Join(", ", skipped)}.");
            if (line.Length == 0)
            {
                if (name == eventName && data is not null)
                {
                    using var document = JsonDocument.Parse(data);
                    return (document.RootElement.Clone(), skipped);
                }
                if (name is not null) skipped.Add(name);
                (name, data) = (null, null);
            }
            else if (line.StartsWith("event: ", StringComparison.Ordinal)) name = line[7..];
            else if (line.StartsWith("data: ", StringComparison.Ordinal)) data = line[6..];
        }
    }
}
