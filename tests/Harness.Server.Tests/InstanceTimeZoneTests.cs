using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

// One zone for the status snapshot, the yield reply, Dreaming's days and commands: the exec variable when it is set,
// else the process's own zone (the node's, for the server).
public sealed class InstanceTimeZoneTests
{
    private static readonly IReadOnlyDictionary<string, string> Links = new Dictionary<string, string> { ["GB"] = "Europe/London" };
    private static TimeZoneInfo Zone(string id, int hours) => TimeZoneInfo.CreateCustomTimeZone(id, TimeSpan.FromHours(hours), id, id);
    private static bool Installed(string id) => File.Exists(Path.Combine("/usr/share/zoneinfo", id));

    [Fact]
    public void TheVariableWinsWhenSetAndTheProcessZoneOtherwise()
    {
        var node = Zone("Europe/Berlin", 1);
        var set = InstanceTimeZone.Resolve("America/Phoenix", node, Links, Installed);
        Assert.Equal(("America/Phoenix", "America/Phoenix"), (set.Id, set.Zone.Id));

        var followed = InstanceTimeZone.Resolve(null, node, Links, Installed);
        Assert.Equal("Europe/Berlin", followed.Id);
        Assert.Same(node, followed.Zone);
        Assert.Same(node, InstanceTimeZone.Resolve("", node, Links, Installed).Zone);

        // A backward-compatibility link is named canonically, as the maintenance status names it.
        Assert.Equal("Europe/London", InstanceTimeZone.Resolve(null, Zone("GB", 0), Links, Installed).Id);
    }

    [Fact]
    public void AZoneWithoutANameIsKeptForTheServerAndNotGivenToCommands()
    {
        var unnamed = Zone("Local", -7);
        var value = InstanceTimeZone.Resolve(null, unnamed, Links, Installed);
        Assert.Null(value.Id);
        Assert.Same(unnamed, value.Zone);
        // Its offset stands in for the abbreviation a zone file would give.
        var at = new DateTimeOffset(2026, 11, 11, 5, 30, 0, TimeSpan.Zero);
        Assert.Equal("date=2026-11-10 (Tuesday) time=22:30 UTC-07:00", RuntimeContextStatusService.LocalSnapshot(at, value));
        Assert.Equal("Paused until 2026-11-10 22:30 UTC-07:00 (2026-11-11T05:30:00Z). Harness will wake this conversation then.\n\nReason: Check.",
            YieldUntilTool.AssistantContent(at.UtcDateTime, "Check.", value));
        // A name whose zone file is not installed is no name either.
        Assert.Null(InstanceTimeZone.Resolve(null, Zone("Mars/Olympus", 0), Links, _ => false).Id);
    }

    [Theory]
    [InlineData("../etc/passwd", "invalid")]
    [InlineData("/etc/localtime", "invalid")]
    [InlineData("Europe/Nowhere", "unavailable")]
    public void ASetVariableMustNameAnInstalledZone(string configured, string problem)
    {
        var error = Assert.Throws<InvalidOperationException>(() => InstanceTimeZone.Resolve(configured, TimeZoneInfo.Utc, Links, Installed));
        Assert.Contains(problem, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void TheSnapshotAndTheYieldReplyNameTheSameZoneAndTime()
    {
        var zone = InstanceTimeZone.Named("Europe/London");
        var at = new DateTimeOffset(2026, 7, 1, 8, 0, 0, TimeSpan.Zero);
        Assert.Equal("date=2026-07-01 (Wednesday) time=09:00 BST", RuntimeContextStatusService.LocalSnapshot(at, zone));
        Assert.StartsWith("Paused until 2026-07-01 09:00 BST (2026-07-01T08:00:00Z). ", YieldUntilTool.AssistantContent(at.UtcDateTime, "Check.", zone));
        // Dreaming's day in that zone starts at its midnight.
        Assert.Equal(new DateTime(2026, 6, 30, 23, 0, 0, DateTimeKind.Utc), LocalDays.DayStart(at.UtcDateTime, zone.Zone));
    }

    // Commands get the zone from the execution image; the Pod names it only when the instance's differs, on the execution
    // container alone, and the admission policy admits exactly that.
    [Fact]
    public void AnOwnerPodNamesTheInstanceZoneOnlyWhenItIsNotTheImages()
    {
        var settings = new OwnerRuntimeSettings("harness-execution", "k8s-cp-03", "harness-exec-runtime:t", "harness-native-worker:t",
            "/srv/harness/workspaces", "/srv/harness/native", "/run/hc", "/srv/harness/tools", "/var/lib/harness/workspaces", "/var/lib/harness/native", "/run/hc",
            6, TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(1));
        string?[] Zones(string? instance, string container)
        {
            using var pod = JsonDocument.Parse(JsonSerializer.Serialize(OwnerPodTemplate.Build(settings, Guid.NewGuid(), Guid.NewGuid(), instance)));
            return [.. pod.RootElement.GetProperty("spec").GetProperty("containers").EnumerateArray()
                .Single(item => item.GetProperty("name").GetString() == container).GetProperty("env").EnumerateArray()
                .Where(item => item.GetProperty("name").GetString() == ExecTool.TimeZoneEnvironmentVariable)
                .Select(item => item.GetProperty("value").GetString())];
        }
        Assert.Empty(Zones(ExecTool.DefaultTimeZone, "exec"));
        Assert.Empty(Zones(null, "exec"));
        Assert.Equal(["Europe/Berlin"], Zones("Europe/Berlin", "exec"));
        Assert.Empty(Zones("Europe/Berlin", "native"));
        // A value the admission policy would refuse is never put on a Pod (the policy denies the whole Pod).
        foreach (var refused in new[] { "..", "Europe/..", "./Europe/Berlin", "/etc/localtime", "Europe//Berlin", "Europe/Ber lin" })
            Assert.Empty(Zones(refused, "exec"));
        Assert.Contains("!e.value.split('/').exists(s, s == '.' || s == '..')",
            File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "../../../../../deploy/kubernetes/base/execution.yaml")), StringComparison.Ordinal);

        var root = Path.Combine(AppContext.BaseDirectory, "../../../../../");
        Assert.Contains("e.name == 'HARNESS_EXEC_TIME_ZONE'", File.ReadAllText(Path.Combine(root, "deploy/kubernetes/base/execution.yaml")), StringComparison.Ordinal);
        Assert.Contains($"ENV {ExecTool.TimeZoneEnvironmentVariable}={ExecTool.DefaultTimeZone}",
            File.ReadAllText(Path.Combine(root, "src/Harness.Server/Dockerfile")), StringComparison.Ordinal);
    }
}
