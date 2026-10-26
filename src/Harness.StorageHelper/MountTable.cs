using System.Globalization;
using System.Text;

namespace Harness.StorageHelper;

internal sealed record MountEntry(int Id, int ParentId, string MountPoint, string FileSystemType, string Source, string SuperOptions);

/// <summary>
/// <c>/proc/self/mountinfo</c> of the helper's mount namespace. Reading it never touches a
/// mounted filesystem, so it is the only way the helper decides whether a project is mounted;
/// path lookups into a mount (stat, readdir) happen only in killable child processes.
/// </summary>
internal static class MountTable
{
    internal const string ProcPath = "/proc/self/mountinfo";

    internal static IReadOnlyList<MountEntry> Read() => Parse(File.ReadAllText(ProcPath));

    internal static IReadOnlyList<MountEntry> Parse(string text)
    {
        var entries = new List<MountEntry>();
        foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            // id parent major:minor root mount-point options [optional...] - type source super-options
            var fields = line.Split(' ');
            var separator = fields.Length < 10 ? -1 : Array.IndexOf(fields, "-", 6);
            if (separator < 0 || separator + 3 > fields.Length
                || !int.TryParse(fields[0], NumberStyles.None, CultureInfo.InvariantCulture, out var id)
                || !int.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out var parent))
                throw new FormatException("The kernel mount table has an unexpected line format.");
            entries.Add(new(id, parent, Unescape(fields[4]), Unescape(fields[separator + 1]),
                Unescape(fields[separator + 2]), separator + 3 < fields.Length ? Unescape(fields[separator + 3]) : ""));
        }
        return entries;
    }

    /// <summary>Mounts stacked exactly at <paramref name="mountPoint"/>, bottom first.</summary>
    internal static IReadOnlyList<MountEntry> At(IReadOnlyList<MountEntry> entries, string mountPoint) =>
        entries.Where(entry => string.Equals(entry.MountPoint, mountPoint, StringComparison.Ordinal)).ToArray();

    // The kernel escapes space, tab, newline and backslash (all ASCII) as three-digit octal.
    private static string Unescape(string field)
    {
        if (!field.Contains('\\')) return field;
        var text = new StringBuilder(field.Length);
        for (var index = 0; index < field.Length; index++)
        {
            if (field[index] == '\\' && IsOctal(field, index + 1))
            {
                text.Append((char)Convert.ToInt32(field.Substring(index + 1, 3), 8));
                index += 3;
            }
            else text.Append(field[index]);
        }
        return text.ToString();
    }

    private static bool IsOctal(string text, int start) =>
        start + 3 <= text.Length && text.Substring(start, 3).All(c => c is >= '0' and <= '7');
}
