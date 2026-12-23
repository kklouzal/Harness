/// <summary>The memory of this container (cgroup v2), in bytes. <paramref name="File"/> is its page cache, tmpfs files
/// (<paramref name="Shared"/>) included.</summary>
internal readonly record struct ContainerMemory(long Limit, long Current, long InactiveFile, long File, long Shared)
{
    internal const string Directory = "/sys/fs/cgroup";

    /// <summary>What programs can still take before the kernel ends one: the kernel gives page cache back first, but not
    /// tmpfs files.</summary>
    internal long Available => Limit - Current + File - Shared;

    /// <summary>The working set (what the kubelet counts: usage less the inactive page cache) as a fraction of the limit.</summary>
    internal double WorkingSetRatio => (double)Math.Max(0, Current - InactiveFile) / Limit;

    /// <summary>Null without a readable, finite limit. Without a readable <c>memory.stat</c> the whole usage counts.</summary>
    internal static ContainerMemory? Read(string directory = Directory)
    {
        try
        {
            // "max" (no limit) does not parse.
            if (!long.TryParse(System.IO.File.ReadAllText(Path.Combine(directory, "memory.max")), out var limit) || limit <= 0
                || !long.TryParse(System.IO.File.ReadAllText(Path.Combine(directory, "memory.current")), out var current))
                return null;
            long inactive = 0, file = 0, shared = 0;
            try
            {
                foreach (var line in System.IO.File.ReadLines(Path.Combine(directory, "memory.stat")))
                    if (line.Split(' ') is [var name, var value] && long.TryParse(value, out var bytes))
                        switch (name)
                        {
                            case "inactive_file": inactive = bytes; break;
                            case "file": file = bytes; break;
                            case "shmem": shared = bytes; break;
                        }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
            return new(limit, current, inactive, file, shared);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return null; }
    }
}
