using System.Globalization;
using System.Text;

// These are shared, visible cgroup ceilings, not available resources or host capacity.
internal sealed record ExecutionResourceBudget(string Cpu, string Memory, string Pids, RuntimeIdentity? Runtime = null)
{
    public static readonly ExecutionResourceBudget Unknown = new("unknown", "unknown", "unknown");
    private const int MaximumFileCharacters = 262_144;
    private const int MaximumDepth = 64;

    internal bool IsValid => ValidValue(Cpu, ["vCPU"]) &&
        ValidValue(Memory, ["B", "KiB", "MiB", "GiB", "TiB", "PiB", "EiB"]) && ValidValue(Pids, ["pids"], integer: true);

    private static bool ValidValue(string? value, string[] units, bool integer = false)
    {
        if (value is "unknown" or "unlimited")
            return true;
        if (value is null || value.Length > 64)
            return false;
        var separator = value.IndexOf(' ');
        if (separator <= 0 || !units.Contains(value[(separator + 1)..], StringComparer.Ordinal))
            return false;
        var number = value[..separator];
        if (number[0] == '.' || number[^1] == '.' || number.Any(character => !char.IsAsciiDigit(character) && character != '.') ||
            (integer && number.Contains('.')))
            return false;
        return decimal.TryParse(number, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out _);
    }

    public static ExecutionResourceBudget Read() => OperatingSystem.IsLinux() ? Read(ReadFile) : Unknown;

    internal static ExecutionResourceBudget Read(Func<string, string?> readFile)
    {
        string? ReadBounded(string path)
        {
            try
            {
                var value = readFile(path);
                return value?.Length <= MaximumFileCharacters ? value : null;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }

        var membership = ReadBounded("/proc/self/cgroup");
        var mounts = ReadBounded("/proc/self/mountinfo");
        if (membership is null || mounts is null)
            return Unknown;

        var entries = membership.Split('\n').Where(line => line.StartsWith("0::", StringComparison.Ordinal)).ToArray();
        if (entries.Length != 1 || !ValidPath(entries[0][3..]))
            return Unknown;
        var group = entries[0][3..];
        string? mountPoint = null;
        string? mountRoot = null;
        foreach (var line in mounts.Split('\n'))
        {
            var fields = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var separator = Array.IndexOf(fields, "-");
            if (separator < 6 || separator + 3 >= fields.Length || fields[separator + 1] != "cgroup2")
                continue;
            var root = DecodeMountPath(fields[3]);
            var point = DecodeMountPath(fields[4]);
            if (root is null || point is null || !IsWithin(group, root))
                continue;
            // Prefer the mount exposing the greatest visible ancestry.
            if (mountRoot is null || root.Length < mountRoot.Length)
            {
                mountRoot = root;
                mountPoint = point;
            }
        }

        if (mountRoot is null || mountPoint is null)
            return Unknown;
        var relative = group[mountRoot.Length..].TrimStart('/');
        var directory = mountPoint.TrimEnd('/') + (relative.Length == 0 ? "" : "/" + relative);
        if (directory.Length == 0)
            directory = "/";
        var cpus = ParseCpuSet(ReadBounded(Child(directory, "cpuset.cpus.effective")));
        decimal? cpuLimit = decimal.MaxValue;
        ulong? memoryLimit = ulong.MaxValue;
        ulong? pidsLimit = ulong.MaxValue;
        var depth = 0;
        while (true)
        {
            if (++depth > MaximumDepth)
                return Unknown;
            cpuLimit = Minimum(cpuLimit, ParseCpuQuota(ReadBounded(Child(directory, "cpu.max"))));
            memoryLimit = Minimum(memoryLimit, ParseLimit(ReadBounded(Child(directory, "memory.max"))));
            pidsLimit = Minimum(pidsLimit, ParseLimit(ReadBounded(Child(directory, "pids.max"))));
            if (directory == mountPoint)
                break;
            var slash = directory.LastIndexOf('/');
            directory = slash == 0 ? "/" : directory[..slash];
        }

        cpuLimit = Minimum(cpuLimit, cpus);
        return new(
            cpuLimit is null ? "unknown" : cpuLimit == decimal.MaxValue ? "unlimited" :
                cpuLimit.Value.ToString("0.############################", CultureInfo.InvariantCulture) + " vCPU",
            memoryLimit is null ? "unknown" : memoryLimit == ulong.MaxValue ? "unlimited" : FormatMemory(memoryLimit.Value),
            pidsLimit is null ? "unknown" : pidsLimit == ulong.MaxValue ? "unlimited" :
                pidsLimit.Value.ToString(CultureInfo.InvariantCulture) + " pids");
    }

    private static string Child(string directory, string name) => directory.TrimEnd('/') + "/" + name;

    private static T? Minimum<T>(T? left, T? right) where T : struct, IComparable<T> =>
        left is null || right is null ? null : left.Value.CompareTo(right.Value) <= 0 ? left : right;

    private static ulong? ParseLimit(string? value)
    {
        value = value?.Trim();
        return value == "max" ? ulong.MaxValue :
            ulong.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var result) && result != ulong.MaxValue
                ? result : null;
    }

    private static decimal? ParseCpuQuota(string? value)
    {
        var fields = value?.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (fields?.Length != 2 || !ulong.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out var period) || period == 0)
            return null;
        if (fields[0] == "max")
            return decimal.MaxValue;
        return ulong.TryParse(fields[0], NumberStyles.None, CultureInfo.InvariantCulture, out var quota) && quota > 0
            ? (decimal)quota / period : null;
    }

    private static decimal? ParseCpuSet(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        long total = 0;
        long previous = -1;
        foreach (var range in value.Trim().Split(','))
        {
            var parts = range.Split('-');
            if (parts.Length is < 1 or > 2 || !uint.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var first))
                return null;
            var last = first;
            if (parts.Length == 2 && !uint.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out last))
                return null;
            if (first <= previous || last < first)
                return null;
            total += (long)last - first + 1;
            previous = last;
        }
        return total;
    }

    private static string FormatMemory(ulong bytes)
    {
        // Round down so display precision never promises more memory than the ceiling.
        var units = new[] { "B", "KiB", "MiB", "GiB", "TiB", "PiB", "EiB" };
        decimal amount = bytes;
        var unit = 0;
        while (amount >= 1024 && unit < units.Length - 1)
        {
            amount /= 1024;
            unit++;
        }
        return (decimal.Floor(amount * 10) / 10).ToString(unit == 0 ? "0" : "0.0", CultureInfo.InvariantCulture) + " " + units[unit];
    }

    private static bool ValidPath(string path) => path == "/" || path.StartsWith('/') &&
        (path == "/" || !path.EndsWith('/')) &&
        !path.Any(character => character == '\0' || character == '\r' || character == '\n') &&
        !path.Split('/').Skip(1).Any(part => part is "" or "." or "..");

    private static bool IsWithin(string path, string root) => root == "/" || path == root ||
        path.StartsWith(root + "/", StringComparison.Ordinal);

    private static string? DecodeMountPath(string encoded)
    {
        var decoded = new StringBuilder(encoded.Length);
        for (var index = 0; index < encoded.Length; index++)
        {
            if (encoded[index] != '\\')
            {
                decoded.Append(encoded[index]);
                continue;
            }
            if (index + 3 >= encoded.Length)
                return null;
            var escape = encoded.Substring(index + 1, 3);
            var character = escape switch { "040" => ' ', "011" => '\t', "012" => '\n', "134" => '\\', _ => '\0' };
            if (character == '\0')
                return null;
            decoded.Append(character);
            index += 3;
        }
        var path = decoded.ToString();
        return ValidPath(path) ? path : null;
    }

    private static string? ReadFile(string path)
    {
        using var reader = new StreamReader(path);
        var maximum = path is "/proc/self/cgroup" or "/proc/self/mountinfo" ? MaximumFileCharacters : 8192;
        var buffer = new char[maximum + 1];
        var length = reader.ReadBlock(buffer, 0, buffer.Length);
        return length > maximum ? null : new string(buffer, 0, length);
    }
}
