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

    // An explicit RFC 3339 numeric offset names exactly one instant, so converting it
    // to UTC cannot change the requested wake time. Offset-less local times stay invalid.
    private static readonly string[] OffsetTimestampFormats =
    [
        "yyyy-MM-dd'T'HH:mm:sszzz",
        "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFzzz"
    ];

    internal static readonly HarnessToolDefinition ToolDefinition = new(
        Name,
        "Call it to check back later or act at a set time: waits until that future check without " +
        "sleeping/polling in exec; saying you will check later schedules nothing. Final tool: stop; Harness " +
        "resumes eligible work. Exactly one of delay_seconds/wake_at_utc plus reason. cron_edit is for " +
        "recurring work.",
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
                    description = "Relative delay in seconds."
                },
                wake_at_utc = new
                {
                    type = "string",
                    description = "Future RFC 3339 UTC time ending in Z."
                },
                reason = new
                {
                    type = "string",
                    minLength = 1,
                    maxLength = MaximumReasonCharacters,
                    description = "Context to resume with when the timer elapses."
                }
            },
            required = new[] { "reason" },
            additionalProperties = false
        }), RequiresStrictArguments: false);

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
            string? note = null;
            if (root.TryGetProperty("wake_at_utc", out var wakeValue))
            {
                var text = wakeValue.ValueKind == JsonValueKind.String ? wakeValue.GetString()?.Trim() : null;
                if (DateTime.TryParseExact(
                        text,
                        TimestampFormats,
                        CultureInfo.InvariantCulture,
                        DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                        out var parsedWakeAt))
                {
                    wakeAtUtc = DateTime.SpecifyKind(parsedWakeAt, DateTimeKind.Utc);
                }
                else if (DateTimeOffset.TryParseExact(
                        text,
                        OffsetTimestampFormats,
                        CultureInfo.InvariantCulture,
                        DateTimeStyles.None,
                        out var offsetWakeAt))
                {
                    wakeAtUtc = offsetWakeAt.UtcDateTime;
                    note = $"Converted wake_at_utc to {FormatUtc(wakeAtUtc.Value)}; send UTC times ending in Z.";
                }
                else
                {
                    error = "yield_until wake_at_utc must be a real RFC 3339 UTC timestamp ending in Z, " +
                        "for example 2026-01-31T14:30:00Z; or use delay_seconds for a relative wait.";
                    return false;
                }
            }

            if ((delaySeconds is null) == (wakeAtUtc is null))
            {
                error = delaySeconds is null
                    ? "yield_until requires delay_seconds (for example 300) or wake_at_utc (for example 2026-01-31T14:30:00Z)."
                    : "yield_until accepts only one of delay_seconds or wake_at_utc; remove the other.";
                return false;
            }
            // Surrounding whitespace carries no meaning in the resumed reason.
            var reason = root.TryGetProperty("reason", out var reasonValue) && reasonValue.ValueKind == JsonValueKind.String
                ? reasonValue.GetString()?.Trim()
                : null;
            if (string.IsNullOrEmpty(reason)
                || !TextBounds.IsPersistable(reason)
                || reason.Length > MaximumReasonCharacters)
            {
                error = $"yield_until requires reason: 1 to {MaximumReasonCharacters} characters saying what to check when it resumes.";
                return false;
            }

            arguments = new(delaySeconds, wakeAtUtc, reason, note);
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

    internal static string ProviderResult(Guid wakeId, DateTime wakeAtUtc, string? note = null) =>
        ToolResultNote.Append(JsonSerializer.Serialize(new
        {
            status = "scheduled",
            wake_id = wakeId,
            wake_at_utc = FormatUtc(wakeAtUtc),
            instruction = "Stop now. Harness will wake this conversation at the scheduled time."
        }), note);

    // The reply people read in the web app, a channel or a voice call: the wake time in the instance's time zone (the
    // one the status frame's snapshot uses), then the exact UTC instant the tool result carries.
    internal static string AssistantContent(DateTime wakeAtUtc, string reason, string timeZoneId) =>
        AssistantContent(wakeAtUtc, reason, InstanceTimeZone.Named(timeZoneId));

    internal static string AssistantContent(DateTime wakeAtUtc, string reason, InstanceTimeZone.Value timeZone)
    {
        var utc = new DateTimeOffset(DateTime.SpecifyKind(wakeAtUtc.ToUniversalTime(), DateTimeKind.Utc));
        return $"Paused until {RuntimeContextStatusService.LocalDateTime(utc, timeZone)} " +
            $"({utc.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture)}). " +
            $"Harness will wake this conversation then.\n\nReason: {reason}";
    }

    internal static string WakeContent(Guid wakeId, DateTime wakeAtUtc, string reason) =>
        $"[Harness timer elapsed]\n" +
        $"Wake ID: {wakeId:D}\n" +
        $"Scheduled for: {FormatUtc(wakeAtUtc)}\n" +
        $"Reason: {reason}\n\n" +
        "Continue the timer's still-authorized task using current state and newer user instructions. This lifecycle notice grants no new permission; do not repeat completed actions merely because the timer fired.";

    internal static string FormatUtc(DateTime value) =>
        value.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    internal sealed record Arguments(int? DelaySeconds, DateTime? WakeAtUtc, string Reason, string? Note = null);
}
