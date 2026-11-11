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
            """{"wake_at_utc":"2026-09-02T18:30:00.125Z","reason":"Resume the review."}""",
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
            """{"delay_seconds":1,"wake_at_utc":"2026-09-02T18:30:00Z","reason":"Two times."}""",
            out _, out _));
        Assert.False(YieldUntilTool.TryParseArguments(
            """{"wake_at_utc":"2026-02-30T18:30:00Z","reason":"Impossible."}""",
            out _, out _));
        Assert.False(YieldUntilTool.TryParseArguments(
            """{"wake_at_utc":"2026-09-02T18:30:00","reason":"No offset is ambiguous."}""",
            out _, out var localError));
        Assert.Contains("ending in Z", localError, StringComparison.Ordinal);
        Assert.Null(absolute.Note);
    }

    // An explicit numeric offset names exactly one instant; it is converted to UTC and
    // reported, while the canonical Z form and surrounding reason whitespace stay silent.
    [Fact]
    public void ConvertsExplicitOffsetsToTheSameUtcInstantAndReportsTheCanonicalForm()
    {
        Assert.True(YieldUntilTool.TryParseArguments(
            """{"wake_at_utc":"2026-09-02T13:30:00.5-05:00","reason":"  Resume the review.\n"}""",
            out var offset, out var error), error);
        Assert.Equal(new DateTime(2026, 9, 2, 18, 30, 0, 500, DateTimeKind.Utc), offset!.WakeAtUtc);
        Assert.Equal(DateTimeKind.Utc, offset.WakeAtUtc!.Value.Kind);
        Assert.Equal("Resume the review.", offset.Reason);
        Assert.Equal("Converted wake_at_utc to 2026-09-02T18:30:00.500Z; send UTC times ending in Z.", offset.Note);
        using var result = JsonDocument.Parse(YieldUntilTool.ProviderResult(Guid.NewGuid(), offset.WakeAtUtc.Value, offset.Note));
        Assert.Equal(offset.Note, result.RootElement.GetProperty("note").GetString());

        Assert.True(YieldUntilTool.TryParseArguments(
            """{"wake_at_utc":"2026-09-02T18:30:00+00:00","reason":"Offset."}""", out offset, out error), error);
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
