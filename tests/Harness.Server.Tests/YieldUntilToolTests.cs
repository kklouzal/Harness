using System.Text;
using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

public sealed class YieldUntilToolTests
{
    [Fact]
    public void ParsesRelativeAndAbsoluteSchedulesWithExactlyOneClockSource()
    {
        Assert.True(YieldUntilTool.TryParseArguments(
            """{"delay_seconds":90,"reason":"Check the deployment."}""",
            out var relative,
            out var relativeError),
            relativeError);
        Assert.Equal(90, relative!.DelaySeconds);
        Assert.Null(relative.WakeAtUtc);

        Assert.True(YieldUntilTool.TryParseArguments(
            """{"wake_at":"2026-09-02T18:30:00.125Z","reason":"Resume the review."}""",
            out var absolute,
            out var absoluteError),
            absoluteError);
        Assert.Null(absolute!.DelaySeconds);
        Assert.Equal(
            new DateTime(2026, 9, 2, 18, 30, 0, 125, DateTimeKind.Utc),
            absolute.WakeAtUtc);

        Assert.False(YieldUntilTool.TryParseArguments(
            """{"reason":"No time."}""", out _, out _));
        Assert.False(YieldUntilTool.TryParseArguments(
            """{"delay_seconds":1,"wake_at":"2026-09-02T18:30:00Z","reason":"Two times."}""",
            out _, out _));
        Assert.False(YieldUntilTool.TryParseArguments(
            """{"wake_at":"2026-02-30T18:30:00Z","reason":"Impossible."}""",
            out _, out _));
        Assert.False(YieldUntilTool.TryParseArguments(
            """{"wake_at":"2026-02-30T18:30:00","reason":"Impossible on any clock."}""",
            out _, out var impossibleError));
        Assert.Contains("on your status snapshot's clock, for example 2026-01-31T14:30:00", impossibleError, StringComparison.Ordinal);
    }

    // gemma4 writes the digits its status snapshot shows (measured: with a UTC parameter it wrote them with a Z, hours
    // off). A time without Z or an offset is therefore the instance's clock, converted by Harness with the zone's rules.
    [Fact]
    public void ATimeWithoutZOrOffsetIsReadOnTheInstancesClockAcrossMidnightAndDaylightSavingChanges()
    {
        static DateTime? Wake(string time, string zone, string name = "wake_at") => YieldUntilTool.TryParseArguments(
            $$"""{"{{name}}":"{{time}}","reason":"Resume."}""", out var parsed, out _, InstanceTimeZone.Named(zone)) ? parsed!.WakeAtUtc : null;
        static DateTime Utc(int month, int day, int hour, int minute = 0) => new(2026, month, day, hour, minute, 0, DateTimeKind.Utc);

        Assert.Equal(Utc(11, 12, 0), Wake("2026-11-11T17:00:00", "America/Phoenix"));
        Assert.Equal(DateTimeKind.Utc, Wake("2026-11-11T17:00:00", "America/Phoenix")!.Value.Kind);
        Assert.Equal(Utc(11, 12, 7, 15), Wake("2026-11-12T00:15", "America/Phoenix")); // Just after midnight, without seconds.
        Assert.Equal(Utc(11, 11, 16), Wake("2026-11-11 17:00", "Europe/Berlin"));
        // Asked on 31 October (daylight time) for the next morning, after the clocks went back: the zone's rule for that day.
        Assert.Equal(Utc(11, 1, 17), Wake("2026-11-01T09:00:00", "America/Los_Angeles"));
        Assert.Equal(Utc(10, 31, 16), Wake("2026-10-31T09:00:00", "America/Los_Angeles"));
        // The hour the clock shows twice is its standard-time pass; the hour it skips does not exist and is refused.
        Assert.Equal(Utc(11, 1, 9, 30), Wake("2026-11-01T01:30:00", "America/Los_Angeles"));
        Assert.Null(Wake("2026-03-08T02:30:00", "America/Los_Angeles"));
        // Z and an offset still name their instant, whatever the zone.
        Assert.Equal(Utc(11, 11, 17), Wake("2026-11-11T17:00:00Z", "America/Phoenix"));
        Assert.Equal(Utc(11, 12, 0), Wake("2026-11-11T17:00:00-07:00", "Europe/Berlin"));
        // The parameter's earlier name (calls in older history) keeps its meaning: an instant, never a local time.
        Assert.Equal(Utc(11, 11, 17), Wake("2026-11-11T17:00:00Z", "America/Phoenix", YieldUntilTool.LegacyWakeAt));
        Assert.Null(Wake("2026-11-11T17:00:00", "America/Phoenix", YieldUntilTool.LegacyWakeAt));
        Assert.False(YieldUntilTool.TryParseArguments(
            """{"wake_at":"2026-11-11T17:00:00","wake_at_utc":"2026-11-11T17:00:00Z","reason":"Twice."}""", out _, out var twice));
        Assert.Contains("remove wake_at_utc", twice, StringComparison.Ordinal);
        // The schema advertises only the current name.
        Assert.True(YieldUntilTool.ToolDefinition.InputSchema.GetProperty("properties").TryGetProperty("wake_at", out _));
        Assert.False(YieldUntilTool.ToolDefinition.InputSchema.GetProperty("properties").TryGetProperty(YieldUntilTool.LegacyWakeAt, out _));
    }

    // An explicit numeric offset names exactly one instant; the result states the wake on the instance's clock and in UTC.
    [Fact]
    public void ConvertsExplicitOffsetsToTheSameUtcInstantAndTheResultStatesBothClocks()
    {
        Assert.True(YieldUntilTool.TryParseArguments(
            """{"wake_at":"2026-09-02T13:30:00.5-05:00","reason":"  Resume the review.\n"}""",
            out var offset, out var error), error);
        Assert.Equal(new DateTime(2026, 9, 2, 18, 30, 0, 500, DateTimeKind.Utc), offset!.WakeAtUtc);
        Assert.Equal(DateTimeKind.Utc, offset.WakeAtUtc!.Value.Kind);
        Assert.Equal("Resume the review.", offset.Reason);
        using var result = JsonDocument.Parse(YieldUntilTool.ProviderResult(Guid.NewGuid(), offset.WakeAtUtc.Value, InstanceTimeZone.Named("America/Phoenix")));
        Assert.Equal("2026-09-02 11:30 MST", result.RootElement.GetProperty("wake_at").GetString());
        Assert.Equal("2026-09-02T18:30:00.500Z", result.RootElement.GetProperty("wake_at_utc").GetString());
        Assert.False(result.RootElement.TryGetProperty("note", out _));

        Assert.True(YieldUntilTool.TryParseArguments(
            """{"wake_at":"2026-09-02T18:30:00+00:00","reason":"Offset."}""", out offset, out error), error);
        Assert.Equal(new DateTime(2026, 9, 2, 18, 30, 0, DateTimeKind.Utc), offset!.WakeAtUtc);
        Assert.False(YieldUntilTool.TryParseArguments(
            """{"delay_seconds":60,"reason":"   "}""", out _, out var reasonError));
        Assert.Contains("reason", reasonError, StringComparison.Ordinal);
    }

    [Fact]
    public void ResolvesAgainstHarnessTimeAndRejectsPastOrExcessiveDeadlines()
    {
        var now = new DateTime(2026, 9, 2, 12, 0, 0, DateTimeKind.Utc);
        var relative = new YieldUntilTool.Arguments(30, null, "Resume.");
        Assert.True(YieldUntilTool.TryResolveWakeAt(
            relative, now, out var wakeAt, out var error), error);
        Assert.Equal(now.AddSeconds(30), wakeAt);

        Assert.False(YieldUntilTool.TryResolveWakeAt(
            new(null, now, "Past."), now, out _, out var pastError));
        Assert.Contains(YieldUntilTool.FormatUtc(now), pastError, StringComparison.Ordinal);
        Assert.False(YieldUntilTool.TryResolveWakeAt(new(null, now, "Past."), now, out _, out pastError, InstanceTimeZone.Named("America/Phoenix")));
        Assert.Equal("yield_until wake time must be in the future; it is now 2026-09-02 05:00 MST on your clock (2026-09-02T12:00:00.000Z).", pastError);
        Assert.False(YieldUntilTool.TryResolveWakeAt(
            new(null, now.AddSeconds(YieldUntilTool.MaximumDelaySeconds + 1L), "Too far."),
            now, out _, out _));
    }

    [Fact]
    public void ProviderAndWakeContentAreBoundedReceiptsWithoutPollingInstructions()
    {
        var id = Guid.NewGuid();
        var wakeAt = new DateTime(2026, 9, 2, 12, 1, 0, DateTimeKind.Utc);
        using var result = JsonDocument.Parse(YieldUntilTool.ProviderResult(id, wakeAt));
        Assert.Equal("scheduled", result.RootElement.GetProperty("status").GetString());
        Assert.Equal(id, result.RootElement.GetProperty("wake_id").GetGuid());
        Assert.Contains("Stop now", result.RootElement.GetProperty("instruction").GetString(),
            StringComparison.Ordinal);

        var content = YieldUntilTool.WakeContent(id, wakeAt, "Check the job.");
        Assert.Contains("Harness timer elapsed", content, StringComparison.Ordinal);
        Assert.Contains("Check the job.", content, StringComparison.Ordinal);
        Assert.DoesNotContain("poll", content, StringComparison.OrdinalIgnoreCase);
        Assert.InRange(content.Length, 1, ConversationWakeStore.MaximumContentCharacters);
    }

    [Fact]
    public void SteeredWakeRespectsTheDurableUtf8MessageBoundary()
    {
        const string content = "Resume with café health checks.";
        var additionBytes = Encoding.UTF8.GetByteCount(
            "\n\n[Harness event delivered during this turn]\n" + content);

        Assert.True(ConversationWakeStore.FitsActiveUserMessage(
            ConversationWakeStore.MaximumMessageBytes - additionBytes, content));
        Assert.False(ConversationWakeStore.FitsActiveUserMessage(
            ConversationWakeStore.MaximumMessageBytes - additionBytes + 1L, content));
    }

    // The reply the user reads names the wake time in the instance's zone (as the status snapshot does) and the exact UTC instant.
    [Theory]
    [InlineData("America/Phoenix", "2026-11-11T05:30:00Z", "Paused until 2026-11-10 22:30 MST (2026-11-11T05:30:00Z). ")]
    [InlineData("Europe/London", "2026-07-01T08:00:30Z", "Paused until 2026-07-01 09:00 BST (2026-07-01T08:00:30Z). ")]
    [InlineData("Europe/London", "2026-12-01T08:00:00Z", "Paused until 2026-12-01 08:00 GMT (2026-12-01T08:00:00Z). ")]
    [InlineData("Etc/UTC", "2026-12-01T08:00:00Z", "Paused until 2026-12-01 08:00 UTC (2026-12-01T08:00:00Z). ")]
    public void TheVisibleReplyGivesTheWakeTimeInTheInstanceZoneAndInUtc(string zone, string wakeAt, string opening)
    {
        var instant = DateTime.Parse(wakeAt, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind);
        Assert.Equal(opening + "Harness will wake this conversation then.\n\nReason: Check the rollout.",
            YieldUntilTool.AssistantContent(instant, "Check the rollout.", zone));
    }
}
