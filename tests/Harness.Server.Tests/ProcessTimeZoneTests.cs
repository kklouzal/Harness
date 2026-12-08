using System.Diagnostics;
using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

// The server's local zone follows the node: TZ names a mounted zone file (deploy/kubernetes/sites/home/README.md#time-zone).
// TimeZoneInfo.Local is process-wide and tests run in parallel, so the zone-dependent cases run in a child test
// process with TZ naming the America/Chicago zone file, as the deployment does; the parent runs them too, in its
// own zone, where the zone-specific ones are skipped.
public sealed class ProcessTimeZoneTests
{
    private const string ChildVariable = "HARNESS_TEST_ZONE_CHILD";
    private const string ZoneFile = "/usr/share/zoneinfo/America/Chicago";

    private static bool Child => Environment.GetEnvironmentVariable(ChildVariable) == "1";

    [Fact]
    public async Task ZoneCasesPassWithTheZoneNamedByAFilePath()
    {
        Assert.SkipWhen(Child, "This is the child run.");
        Assert.SkipUnless(OperatingSystem.IsLinux() && File.Exists(ZoneFile), "Needs the Linux zoneinfo database.");
        var assembly = typeof(ProcessTimeZoneTests).Assembly.Location;
        var host = Environment.ProcessPath!;
        var start = new ProcessStartInfo(host)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        if (Path.GetFileNameWithoutExtension(host) == "dotnet") start.ArgumentList.Add(assembly);
        foreach (var argument in new[] { "--filter-class", typeof(ProcessTimeZoneCases).FullName! })
            start.ArgumentList.Add(argument);
        start.Environment["TZ"] = ZoneFile;
        start.Environment[ChildVariable] = "1";
        // The child needs no database and must never touch (or clean up) this run's.
        start.Environment.Remove("HARNESS_TEST_POSTGRES");
        start.Environment.Remove("HARNESS_TEST_SCHEMA");
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
        var error = process.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(3));
        try { await process.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException) { process.Kill(entireProcessTree: true); throw; }
        var log = await output + await error;
        Assert.True(process.ExitCode == 0, log);
        // Every case ran; none was skipped as "not the child".
        Assert.Contains("skipped: 0", log, StringComparison.Ordinal);
    }

    // .NET may identify a mounted zone file by a backward-compatibility link, or not at all ("Local").
    [Fact]
    public void ZoneNamesResolveLinksAndShowAnOffsetForAnUnnamedZone()
    {
        var file = Path.GetTempFileName();
        try
        {
            File.WriteAllLines(file, ["# version 2026a", "Z Europe/London -0:1:15 - LMT 1847 D", "L Europe/London GB",
                "L Asia/Kolkata Asia/Calcutta", "R x 1 2 - Mar lastSu 1u 1 S"]);
            var links = ServerTimeZoneName.Links(file);
            Assert.Equal(2, links.Count);
            var at = new DateTime(2026, 7, 1, 12, 0, 0, DateTimeKind.Utc);
            TimeZoneInfo Zone(string id, double hours) =>
                TimeZoneInfo.CreateCustomTimeZone(id, TimeSpan.FromHours(hours), "display", "standard");
            Assert.Equal("Europe/London", ServerTimeZoneName.Describe(Zone("GB", 0), at, links));
            Assert.Equal("Asia/Kolkata", ServerTimeZoneName.Describe(Zone("Asia/Calcutta", 5.5), at, links));
            Assert.Equal("America/Phoenix", ServerTimeZoneName.Describe(Zone("America/Phoenix", -7), at, links));
            Assert.Equal("UTC-07:00", ServerTimeZoneName.Describe(Zone("Local", -7), at, links));
            Assert.Equal("UTC+05:30", ServerTimeZoneName.Describe(Zone("Local", 5.5), at, links));
            Assert.Empty(ServerTimeZoneName.Links(file + ".missing"));
        }
        finally { File.Delete(file); }
    }

    public sealed class ProcessTimeZoneCases
    {
        private static void RequireChild()
        {
            Assert.SkipUnless(Child, "Runs in the child process with TZ naming a zone file.");
            Assert.Equal(TimeSpan.FromHours(-5), TimeZoneInfo.Local.GetUtcOffset(new DateTime(2026, 7, 1, 12, 0, 0, DateTimeKind.Utc)));
        }

        // The status shows the canonical IANA name and the next local midnight, from the production clock.
        [Fact]
        public void MaintenanceStatusUsesTheZoneFile()
        {
            RequireChild();
            var store = new MemoryMaintenanceStore("Host=unused", TimeProvider.System);
            Assert.Equal("America/Chicago", store.TimeZoneName);
            Assert.Equal(new DateTime(2026, 11, 2, 6, 0, 0, DateTimeKind.Utc),
                store.NextDayStart(new DateTime(2026, 11, 1, 12, 0, 0, DateTimeKind.Utc)));
            Assert.Equal(new DateTime(2026, 3, 9, 5, 0, 0, DateTimeKind.Utc),
                store.NextDayStart(new DateTime(2026, 3, 8, 6, 0, 0, DateTimeKind.Utc)));
        }

        // Chicago repeats 01:00-01:59 on 1 November 2026: each offset names its own instant.
        [Theory]
        [InlineData("2026-11-01T01:30:00-05:00", "2026-11-01T06:30:00Z")]
        [InlineData("2026-11-01T01:30:00-04:00", "2026-11-01T05:30:00Z")]
        [InlineData("2026-11-01T08:30:00+02:00", "2026-11-01T06:30:00Z")]
        [InlineData("2026-11-01T06:30:00.123Z", "2026-11-01T06:30:00.123Z")]
        [InlineData("2026-03-08T02:30:00-06:00", "2026-03-08T08:30:00Z")]
        public void ChannelTimestampsConvertByTheirOwnOffset(string text, string expected)
        {
            var utc = DateTimeOffset.Parse(expected, System.Globalization.CultureInfo.InvariantCulture).UtcDateTime;
            Assert.True(ChannelTimestamps.TryParseUtc(text, out var parsed));
            Assert.Equal((utc, DateTimeKind.Utc), (parsed, parsed.Kind));
            using var json = JsonDocument.Parse(JsonSerializer.Serialize(text));
            Assert.True(ChannelTimestamps.TryGetUtc(json.RootElement, out var fromJson));
            Assert.Equal((utc, DateTimeKind.Utc), (fromJson, fromJson.Kind));
        }

        [Theory]
        [InlineData("2026-11-01T01:30:00")]
        [InlineData("not a time")]
        [InlineData("")]
        [InlineData(null)]
        public void ChannelTimestampsWithoutAnOffsetAreRejected(string? text)
        {
            Assert.False(ChannelTimestamps.TryParseUtc(text, out _));
            using var json = JsonDocument.Parse(JsonSerializer.Serialize(text));
            Assert.False(ChannelTimestamps.TryGetUtc(json.RootElement, out _));
        }

        // A team-message cursor without an offset stays UTC, whatever the server's zone.
        [Theory]
        [InlineData("2026-11-01T01:30:00", "2026-11-01T01:30:00Z")]
        [InlineData("2026-11-01T01:30:00-05:00", "2026-11-01T06:30:00Z")]
        [InlineData("2026-11-01T06:30:00Z", "2026-11-01T06:30:00Z")]
        public void TeamCursorTimesWithoutAnOffsetAreUtc(string text, string expected)
        {
            Assert.True(FeatureEndpoints.TryParseTeamCursorTime(text, out var parsed));
            Assert.Equal(DateTimeOffset.Parse(expected, System.Globalization.CultureInfo.InvariantCulture).UtcDateTime, parsed);
        }
    }
}
