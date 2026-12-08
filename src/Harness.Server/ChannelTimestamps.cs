using System.Globalization;
using System.Text.Json;

// Timestamps a channel adapter (Cloak) reports must name their offset ("Z" or ±hh:mm); one without is ambiguous
// and rejected. The offset converts them to UTC directly, never through the server's local zone, which follows the
// node (deploy/kubernetes/sites/home/README.md#time-zone). The accepted text is unchanged: what DateTime.TryParse accepts with
// RoundtripKind (current culture) or, for JSON values, the JSON ISO 8601 profile.
internal static class ChannelTimestamps
{
    internal static bool TryParseUtc(string? text, out DateTime utc)
    {
        utc = default;
        if (!DateTime.TryParse(text, null, DateTimeStyles.RoundtripKind, out var parsed)
            || parsed.Kind == DateTimeKind.Unspecified
            || !DateTimeOffset.TryParse(text, null, DateTimeStyles.None, out var value))
            return false;
        utc = value.UtcDateTime;
        return true;
    }

    internal static bool TryGetUtc(JsonElement value, out DateTime utc)
    {
        utc = default;
        if (value.ValueKind != JsonValueKind.String || !value.TryGetDateTime(out var parsed)
            || parsed.Kind == DateTimeKind.Unspecified || !value.TryGetDateTimeOffset(out var offset))
            return false;
        utc = offset.UtcDateTime;
        return true;
    }
}
