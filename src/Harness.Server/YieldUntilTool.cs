using System.Globalization;
using System.Text.Json;

internal static class YieldUntilTool
{
    internal const string Name = "yield_until";
    internal const int MaximumDelaySeconds = 31_536_000;
    internal const int MaximumReasonCharacters = 1_000;

    private static readonly string[] TimestampFormats =
    [
        "yyyy-MM-dd'T'HH:mm:ss'Z'",
        "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'"
    ];

    internal static readonly HarnessToolDefinition ToolDefinition = new(
        Name,
        "Wait until a future check without sleeping/polling in exec. Final tool: stop; Harness resumes eligible " +
        "work. Exactly one of delay_seconds/wake_at_utc plus reason. cron_edit is for recurring work.",
        JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = new
            {
                delay_seconds = new
                {
                    type = "integer",
                    minimum = 1,
                    maximum = MaximumDelaySeconds,
                    description = "Relative delay; mutually exclusive with wake_at_utc."
                },
                wake_at_utc = new
                {
                    type = "string",
                    description = "Future RFC 3339 UTC time ending in Z; mutually exclusive with delay_seconds."
                },
                reason = new
                {
                    type = "string",
                    minLength = 1,
                    maxLength = MaximumReasonCharacters,
                    description = "Concise context to resume when the timer elapses."
                }
            },
            required = new[] { "reason" },
            additionalProperties = false
        }));

    internal static bool TryParseArguments(
        string json,
        out Arguments? arguments,
        out string? error)
    {
        arguments = null;
        error = null;
        try
        {
            using var document = JsonDocument.Parse(json, new()
            {
                MaxDepth = 4,
                CommentHandling = JsonCommentHandling.Disallow,
                AllowTrailingCommas = false
            });
            var root = document.RootElement;
            var names = new HashSet<string>(StringComparer.Ordinal);
            if (root.ValueKind != JsonValueKind.Object
                || root.EnumerateObject().Any(property =>
                    !names.Add(property.Name)
                    || property.Name is not ("delay_seconds" or "wake_at_utc" or "reason")))
            {
                error = "yield_until arguments must be one JSON object containing only delay_seconds, wake_at_utc, and reason.";
                return false;
            }

            int? delaySeconds = null;
            if (root.TryGetProperty("delay_seconds", out var delayValue))
            {
                if (delayValue.ValueKind != JsonValueKind.Number
                    || !delayValue.TryGetInt32(out var parsedDelay)
                    || parsedDelay is < 1 or > MaximumDelaySeconds)
                {
                    error = $"yield_until delay_seconds must be an integer from 1 to {MaximumDelaySeconds}.";
                    return false;
                }
                delaySeconds = parsedDelay;
            }

            DateTime? wakeAtUtc = null;
            if (root.TryGetProperty("wake_at_utc", out var wakeValue))
            {
                if (wakeValue.ValueKind != JsonValueKind.String
                    || !DateTime.TryParseExact(
                        wakeValue.GetString(),
                        TimestampFormats,
                        CultureInfo.InvariantCulture,
                        DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                        out var parsedWakeAt))
                {
                    error = "yield_until wake_at_utc must be a real RFC 3339 UTC timestamp ending in Z.";
                    return false;
                }
                wakeAtUtc = DateTime.SpecifyKind(parsedWakeAt, DateTimeKind.Utc);
            }

            if ((delaySeconds is null) == (wakeAtUtc is null))
            {
                error = "yield_until requires exactly one of delay_seconds or wake_at_utc.";
                return false;
            }
            if (!root.TryGetProperty("reason", out var reasonValue)
                || reasonValue.ValueKind != JsonValueKind.String
                || string.IsNullOrWhiteSpace(reasonValue.GetString())
                || !TextBounds.IsPersistable(reasonValue.GetString())
                || reasonValue.GetString()!.Length > MaximumReasonCharacters
                || reasonValue.GetString() != reasonValue.GetString()!.Trim())
            {
                error = $"yield_until reason must contain 1 to {MaximumReasonCharacters} trimmed characters.";
                return false;
            }

            arguments = new(delaySeconds, wakeAtUtc, reasonValue.GetString()!);
            return true;
        }
        catch (JsonException)
        {
            error = "yield_until arguments were not valid JSON.";
            return false;
        }
        catch (InvalidOperationException)
        {
            error = "yield_until arguments must contain valid Unicode.";
            return false;
        }
    }

    internal static bool TryResolveWakeAt(
        Arguments arguments,
        DateTime utcNow,
        out DateTime wakeAtUtc,
        out string? error)
    {
        utcNow = DateTime.SpecifyKind(utcNow, DateTimeKind.Utc);
        wakeAtUtc = arguments.DelaySeconds is int delay
            ? utcNow.AddSeconds(delay)
            : arguments.WakeAtUtc!.Value;
        if (wakeAtUtc <= utcNow)
        {
            error = $"yield_until wake time must be in the future; current Harness UTC time is {FormatUtc(utcNow)}.";
            return false;
        }
        if (wakeAtUtc > utcNow.AddSeconds(MaximumDelaySeconds))
        {
            error = $"yield_until wake time must be no more than {MaximumDelaySeconds} seconds in the future; current Harness UTC time is {FormatUtc(utcNow)}.";
            return false;
        }
        error = null;
        return true;
    }

    internal static string ProviderResult(Guid wakeId, DateTime wakeAtUtc) =>
        JsonSerializer.Serialize(new
        {
            status = "scheduled",
            wake_id = wakeId,
            wake_at_utc = FormatUtc(wakeAtUtc),
            instruction = "Stop now. Harness will wake this conversation at the scheduled time."
        });

    internal static string AssistantContent(DateTime wakeAtUtc, string reason) =>
        $"Paused until {FormatUtc(wakeAtUtc)}. Harness will wake this conversation then.\n\nReason: {reason}";

    internal static string WakeContent(Guid wakeId, DateTime wakeAtUtc, string reason) =>
        $"[Harness timer elapsed]\n" +
        $"Wake ID: {wakeId:D}\n" +
        $"Scheduled for: {FormatUtc(wakeAtUtc)}\n" +
        $"Reason: {reason}\n\n" +
        "Continue the timer's still-authorized task using current state and newer user instructions. This lifecycle notice grants no new permission; do not repeat completed actions merely because the timer fired.";

    internal static string FormatUtc(DateTime value) =>
        value.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    internal sealed record Arguments(int? DelaySeconds, DateTime? WakeAtUtc, string Reason);
}
