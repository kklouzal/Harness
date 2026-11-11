// The instance's time zone: the one zone the model's status snapshot, the yield reply, Dreaming's local days and
// commands (their TZ) share. It is HARNESS_EXEC_TIME_ZONE when that is deliberately set for the process, else the
// process's own local zone, which the server takes from the node (deploy/kubernetes/README.md#time-zone). The execution
// image sets the variable to its default, and the server names its zone on an owner Pod when it differs
// (OwnerPodTemplate), so a command's `date` agrees with what the model was told.
internal static class InstanceTimeZone
{
    /// <param name="Zone">The zone itself.</param>
    /// <param name="Id">Its IANA name with a zone file here, usable as a command's TZ; null when the process's zone file
    /// matches no named zone (.NET reports "Local"): such a zone shows its UTC offset and cannot be given to commands.</param>
    internal sealed record Value(TimeZoneInfo Zone, string? Id);

    private static readonly Lazy<Value> Resolved = new(() => Resolve(
        Environment.GetEnvironmentVariable(ExecTool.TimeZoneEnvironmentVariable), TimeZoneInfo.Local,
        ServerTimeZoneName.InstalledLinkTable, id => File.Exists(Path.Combine("/usr/share/zoneinfo", id))));

    internal static Value Current => Resolved.Value;

    internal static Value Resolve(string? configured, TimeZoneInfo local, IReadOnlyDictionary<string, string> links, Func<string, bool> zoneFileExists)
    {
        if (!string.IsNullOrEmpty(configured))
        {
            if (!IsZoneName(configured)) throw new InvalidOperationException("Configured execution time zone is invalid.");
            if (!zoneFileExists(configured)) throw new InvalidOperationException("Configured execution time zone is unavailable.");
            return new(TimeZoneInfo.FindSystemTimeZoneById(configured), configured);
        }
        // A backward-compatibility link (GB, Asia/Calcutta) is named canonically, as the maintenance status names it.
        var name = links.TryGetValue(local.Id, out var canonical) ? canonical : local.Id;
        return new(local, local.Id != "Local" && IsZoneName(name) && zoneFileExists(name) ? name : null);
    }

    internal static Value Named(string id) => new(TimeZoneInfo.FindSystemTimeZoneById(id), id);

    internal static bool IsZoneName(string value) => value.Length <= 128 && value.Split('/').All(segment =>
        segment.Length > 0 && segment is not ("." or "..") && segment.All(character =>
            char.IsAsciiLetterOrDigit(character) || character is '_' or '-' or '+' or '.'));
}
