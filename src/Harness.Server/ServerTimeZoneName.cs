using System.Globalization;

// The name shown for the server's time zone. With TZ naming a zone file (deploy/kubernetes/sites/home/README.md#time-zone),
// .NET identifies the zone by finding a zoneinfo file with the same content. That may be a backward-compatibility
// link rather than the canonical IANA name (GB for Europe/London, Asia/Calcutta for Asia/Kolkata; checked with the
// aspnet 10.0.14 image), or no file at all, when the Id is "Local" and the display names are meaningless ("GMT"
// for a -07:00 zone). Links resolve through the installed tzdata's own link table; an unnamed zone shows its offset.
internal static class ServerTimeZoneName
{
    private static readonly Lazy<IReadOnlyDictionary<string, string>> InstalledLinks = new(() =>
        Links(Path.Combine(Environment.GetEnvironmentVariable("TZDIR") is { Length: > 0 } directory
            ? directory : "/usr/share/zoneinfo", "tzdata.zi")));

    internal static IReadOnlyDictionary<string, string> InstalledLinkTable => InstalledLinks.Value;

    internal static string Describe(TimeZoneInfo zone, DateTime instantUtc) =>
        Describe(zone, instantUtc, InstalledLinks.Value);

    internal static string Describe(TimeZoneInfo zone, DateTime instantUtc, IReadOnlyDictionary<string, string> links)
    {
        if (zone.Id != "Local") return links.TryGetValue(zone.Id, out var target) ? target : zone.Id;
        var offset = zone.GetUtcOffset(instantUtc);
        return "UTC" + (offset < TimeSpan.Zero ? "-" : "+") + offset.Duration().ToString(@"hh\:mm", CultureInfo.InvariantCulture);
    }

    // tzdata.zi link lines: "L TARGET LINK".
    internal static IReadOnlyDictionary<string, string> Links(string path)
    {
        var links = new Dictionary<string, string>(StringComparer.Ordinal);
        IEnumerable<string> lines;
        try { lines = File.ReadLines(path); }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            // No compiled tzdata source (a non-Linux host): Ids are shown as .NET reports them.
            return links;
        }
        foreach (var line in lines)
        {
            if (!line.StartsWith("L ", StringComparison.Ordinal)) continue;
            var fields = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length == 3) links[fields[2]] = fields[1];
        }
        return links;
    }
}
