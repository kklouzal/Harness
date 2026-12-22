using System.Buffers;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Harness.Storage;
using Microsoft.Win32.SafeHandles;

internal enum PlaywrightProcessObservationKind { Unmatched, Gone, Daemon, Unknown }

// Discovery metadata only. Neither argv, cwd, UID nor this returned numeric PID
// proves ownership or physical settlement. The native owner must pin/revalidate
// StartTicks and its actual adopted-child relationship before acting.
// Workspace is the agent root; ActualWorkingDirectory preserves the pinned cwd
// because a nested .playwright marker can select a different SDK namespace.
internal sealed record PlaywrightProcessObservation(int ProcessId, PlaywrightProcessObservationKind Kind,
    string? Workspace = null, string? RuntimeSession = null, int? ParentProcessId = null,
    ulong? StartTicks = null, string? Error = null, string? ActualWorkingDirectory = null);

internal sealed record PlaywrightProcessScan(IReadOnlyList<PlaywrightProcessObservation> Observations,
    bool Complete, string? Error);

internal static class PlaywrightProcessObservationReader
{
    internal const int MaximumProcesses = 4096;
    internal const int MaximumCommandLineBytes = 64 * 1024;
    internal const int MaximumStatBytes = 8192;
    internal const int MaximumWorkingDirectoryBytes = 4096;
    private static readonly int ODirectory = LinuxOpenFlags.Directory;
    private static readonly int ONoFollow = LinuxOpenFlags.NoFollow;
    private const int OCloexec = LinuxOpenFlags.CloseOnExec;
    private const int OPath = LinuxOpenFlags.PathOnly;
    private const int ErrorInterrupted = 4;
    private const int ErrorNotFound = 2;
    private const int ErrorNoProcess = 3;
    private const string NodeExecutable = "/usr/local/bin/node";
    private const string DaemonScript = "/opt/harness-browser/node_modules/playwright-core/lib/entry/cliDaemon.js";
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly byte[] DaemonPrefix = Utf8.GetBytes(NodeExecutable + "\0" + DaemonScript + "\0");

    internal static PlaywrightProcessObservation Observe(int processId, string workspaceRoot)
    {
        if (!OperatingSystem.IsLinux()) return Unknown(processId, "unsupported_platform");
        if (processId <= 0) return Unknown(processId, "invalid_process_id");
        try
        {
            using var root = OpenDirectory("/proc");
            return ObserveFromRoot(root, processId, NormalizeRoot(workspaceRoot));
        }
        catch (Exception error) when (IsObservationFailure(error))
        { return Unknown(processId, Diagnostic(error)); }
    }

    internal static PlaywrightProcessScan Scan(string workspaceRoot)
    {
        var observations = new List<PlaywrightProcessObservation>();
        if (!OperatingSystem.IsLinux()) return new(observations.AsReadOnly(), false, "unsupported_platform");
        try
        {
            var workspace = NormalizeRoot(workspaceRoot);
            using var root = OpenDirectory("/proc");
            // This is discovery, never an atomic process census. The native root
            // owns its descendants independently of this best-effort enumeration.
            return ScanPinnedRoot(root, ProcessIds(), workspace);
        }
        catch (Exception error) when (IsObservationFailure(error))
        { return new(observations.AsReadOnly(), false, Diagnostic(error)); }
    }

    private static IEnumerable<int> ProcessIds()
    {
        foreach (var entry in Directory.EnumerateDirectories("/proc"))
            if (int.TryParse(Path.GetFileName(entry), NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0)
                yield return id;
    }

    internal static PlaywrightProcessScan ScanPinnedRoot(SafeFileHandle root, IEnumerable<int> processIds, string workspaceRoot)
    {
        var observations = new List<PlaywrightProcessObservation>();
        try
        {
            var workspace = NormalizeRoot(workspaceRoot);
            using var entries = processIds.GetEnumerator();
            while (entries.MoveNext())
            {
                var id = entries.Current;
                if (observations.Count == MaximumProcesses)
                    return new(observations.AsReadOnly(), false, "process_scan_bound");
                if (id <= 0)
                {
                    observations.Add(Unknown(id, "invalid_process_id"));
                    return new(observations.AsReadOnly(), false, "invalid_process_id");
                }
                observations.Add(ObserveFromRoot(root, id, workspace));
            }
            return new(observations.AsReadOnly(), observations.All(item => item.Kind != PlaywrightProcessObservationKind.Unknown),
                observations.Any(item => item.Kind == PlaywrightProcessObservationKind.Unknown) ? "process_observation_unknown" : null);
        }
        catch (Exception error) when (IsObservationFailure(error))
        { return new(observations.AsReadOnly(), false, Diagnostic(error)); }
    }

    private static PlaywrightProcessObservation ObserveFromRoot(SafeFileHandle root, int id, string workspace)
    {
        var descriptor = OpenAt(root, id.ToString(CultureInfo.InvariantCulture), OPath | ODirectory | ONoFollow | OCloexec);
        if (descriptor < 0)
        {
            var error = Marshal.GetLastPInvokeError();
            return IsGone(error) ? new(id, PlaywrightProcessObservationKind.Gone)
                : Unknown(id, $"process_open_errno_{error}");
        }
        using var process = new SafeFileHandle((IntPtr)descriptor, ownsHandle: true);
        return ObservePinned(process, id, workspace);
    }

    // Borrowed handle: caller keeps this directory alive through the complete
    // synchronous observation. Linux procfs pins the old task identity: after
    // exit, relative operations never inspect a new task reusing the number.
    // https://docs.kernel.org/filesystems/proc.html#process-specific-subdirectories
    internal static PlaywrightProcessObservation ObservePinned(SafeFileHandle process, int id, string workspaceRoot)
    {
        try
        {
            // Other processes of the Pod run commands with any argument bytes and up to
            // 2 MiB of them: only a command line that starts as the daemon's is judged.
            var commandLine = ReadText(process, "cmdline", MaximumCommandLineBytes, DaemonPrefix);
            if (commandLine is null) return new(id, PlaywrightProcessObservationKind.Unmatched);
            if (!TryDaemonCommandLine(commandLine, out var session, out var malformed))
                return malformed ? Unknown(id, "malformed_command_line") : new(id, PlaywrightProcessObservationKind.Unmatched);
            var first = ReadStat(process, id);
            var workingDirectory = ReadWorkingDirectory(process);
            var last = ReadStat(process, id);
            // Scheduling can change R/S between reads; it is not identity.
            if (first.Parent != last.Parent || first.Start != last.Start)
                return Unknown(id, "process_metadata_changed");
            if (!TryWorkspace(NormalizeRoot(workspaceRoot), workingDirectory, out var workspace))
                return new(id, PlaywrightProcessObservationKind.Unmatched);
            return new(id, PlaywrightProcessObservationKind.Daemon, workspace, session, first.Parent, first.Start,
                ActualWorkingDirectory: workingDirectory);
        }
        catch (ProcReadException error) when (IsGone(error.NativeError))
        {
            // ENOENT for cwd can describe an unavailable main thread, not task
            // exit. Only stat's own disappearance proves this pinned task gone.
            try { _ = ReadStat(process, id); }
            catch (ProcReadException gone) when (IsGone(gone.NativeError))
            { return new(id, PlaywrightProcessObservationKind.Gone); }
            catch (Exception unknown) when (IsObservationFailure(unknown))
            { return Unknown(id, Diagnostic(unknown)); }
            return Unknown(id, Diagnostic(error));
        }
        catch (Exception error) when (IsObservationFailure(error))
        { return Unknown(id, Diagnostic(error)); }
    }

    internal static bool TryDaemonCommandLine(string commandLine, out string? session, out bool malformed)
    {
        session = null;
        malformed = false;
        var remaining = commandLine.AsSpan();
        if (!TakeArgument(ref remaining, out var executable) || !executable.SequenceEqual(NodeExecutable)
            || !TakeArgument(ref remaining, out var script) || !script.SequenceEqual(DaemonScript)) return false;
        if (commandLine[^1] != '\0' || !TakeArgument(ref remaining, out var name) || name.Length is < 1 or > 256)
        { malformed = true; return false; }
        foreach (var character in name)
            if (char.IsControl(character)) { malformed = true; return false; }
        while (remaining.Length > 0)
            if (!TakeArgument(ref remaining, out var option) || !IsDaemonOption(option))
            { malformed = true; return false; }
        session = name.ToString();
        return true;
    }

    private static bool TakeArgument(ref ReadOnlySpan<char> remaining, out ReadOnlySpan<char> value)
    {
        var end = remaining.IndexOf('\0');
        value = end < 0 ? [] : remaining[..end];
        if (end < 0) return false;
        remaining = remaining[(end + 1)..];
        return true;
    }

    // Mirrors pinned Playwright session.js startDaemon argv; no shell splitting,
    // substring executable match or invented launch option is admitted.
    private static bool IsDaemonOption(ReadOnlySpan<char> value) => value is "--headed" or "--mobile" or "--persistent" or "--extension"
        || value.StartsWith("--device=", StringComparison.Ordinal) || value.StartsWith("--browser=", StringComparison.Ordinal)
        || value.StartsWith("--profile=", StringComparison.Ordinal) || value.StartsWith("--config=", StringComparison.Ordinal)
        || value.StartsWith("--idle-timeout=", StringComparison.Ordinal) || value.StartsWith("--cdp=", StringComparison.Ordinal)
        || value.StartsWith("--endpoint=", StringComparison.Ordinal);

    private readonly record struct ProcessStat(int Parent, ulong Start);

    private static ProcessStat ReadStat(SafeFileHandle process, int expectedId)
    {
        var text = ReadText(process, "stat", MaximumStatBytes, [])!;
        var open = text.IndexOf('(');
        var close = text.LastIndexOf(')');
        if (open < 2 || close <= open || close + 2 >= text.Length || text[open - 1] != ' '
            || !int.TryParse(text.AsSpan(0, open - 1), NumberStyles.None, CultureInfo.InvariantCulture, out var id)
            || id != expectedId || text[close + 1] != ' ')
            throw new InvalidDataException("malformed_process_stat");
        // Field3 starts after comm's final ')'; starttime is field22, index19.
        var fields = text[(close + 2)..].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (fields.Length < 20 || fields[0].Length != 1
            || "RSDZTtWXxKPI".IndexOf(fields[0][0]) < 0
            || !int.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out var parent) || parent < 0
            || !ulong.TryParse(fields[19], NumberStyles.None, CultureInfo.InvariantCulture, out var start))
            throw new InvalidDataException("malformed_process_stat");
        return new(parent, start);
    }

    // Null when the file does not begin with the given prefix; its rest is then neither read, bounded nor decoded.
    private static string? ReadText(SafeFileHandle process, string name, int maximum, ReadOnlySpan<byte> prefix)
    {
        var descriptor = OpenAt(process, name, ONoFollow | OCloexec);
        if (descriptor < 0) throw new ProcReadException(Marshal.GetLastPInvokeError());
        using var handle = new SafeFileHandle((IntPtr)descriptor, ownsHandle: true);
        using var stream = new FileStream(handle, FileAccess.Read, bufferSize: 4096, isAsync: false);
        var buffer = ArrayPool<byte>.Shared.Rent(maximum + 1);
        try
        {
            var length = 0;
            while (length <= maximum)
            {
                var count = stream.Read(buffer, length, maximum + 1 - length);
                if (count == 0) return length < prefix.Length ? null : Utf8.GetString(buffer, 0, length);
                length += count;
                var compared = Math.Min(length, prefix.Length);
                if (!buffer.AsSpan(0, compared).SequenceEqual(prefix[..compared])) return null;
            }
            throw new InvalidDataException("process_metadata_bound");
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    private static string ReadWorkingDirectory(SafeFileHandle process)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(MaximumWorkingDirectoryBytes + 1);
        try
        {
            nint length;
            do { length = ReadLinkAt(process, "cwd", buffer, (nuint)(MaximumWorkingDirectoryBytes + 1)); }
            while (length < 0 && Marshal.GetLastPInvokeError() == ErrorInterrupted);
            if (length < 0) throw new ProcReadException(Marshal.GetLastPInvokeError());
            if (length is 0 or > MaximumWorkingDirectoryBytes) throw new InvalidDataException("process_cwd_bound");
            var path = Utf8.GetString(buffer, 0, (int)length);
            if (!Path.IsPathFullyQualified(path) || path.Contains('\0') || path.EndsWith(" (deleted)", StringComparison.Ordinal))
                throw new InvalidDataException("process_cwd_unavailable");
            return path;
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    private static string NormalizeRoot(string root) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));

    private static bool TryWorkspace(string root, string directory, out string? workspace)
    {
        workspace = null;
        var relative = Path.GetRelativePath(root, Path.GetFullPath(directory));
        if (relative == "." || relative == ".." || Path.IsPathRooted(relative)
            || relative.StartsWith("../", StringComparison.Ordinal)) return false;
        var slash = relative.IndexOf(Path.DirectorySeparatorChar);
        var agent = slash < 0 ? relative : relative[..slash];
        if (!Guid.TryParseExact(agent, "D", out _)) return false;
        workspace = Path.Combine(root, agent);
        return true;
    }

    private static SafeFileHandle OpenDirectory(string path)
    {
        var descriptor = Open(path, OPath | ODirectory | ONoFollow | OCloexec);
        if (descriptor < 0) throw new ProcReadException(Marshal.GetLastPInvokeError());
        return new((IntPtr)descriptor, ownsHandle: true);
    }

    private static bool IsGone(int error) => error is ErrorNotFound or ErrorNoProcess;
    private static bool IsObservationFailure(Exception error) => error is IOException or InvalidDataException or UnauthorizedAccessException
        or ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception;
    private static string Diagnostic(Exception error) => error is ProcReadException native
        ? $"process_metadata_errno_{native.NativeError}" : error is DecoderFallbackException ? "invalid_metadata_utf8"
            : error is InvalidDataException ? "invalid_or_oversized_process_metadata" : "process_observation_failed";
    private static PlaywrightProcessObservation Unknown(int id, string error) => new(id, PlaywrightProcessObservationKind.Unknown, Error: error);
    private sealed class ProcReadException(int nativeError) : IOException("Process metadata read failed.")
    { internal int NativeError { get; } = nativeError; }

    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    [DllImport("libc", EntryPoint = "open", SetLastError = true, CharSet = CharSet.Ansi,
        BestFitMapping = false, ThrowOnUnmappableChar = true)]
    private static extern int Open(string path, int flags);

    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    [DllImport("libc", EntryPoint = "openat", SetLastError = true, CharSet = CharSet.Ansi,
        BestFitMapping = false, ThrowOnUnmappableChar = true)]
    private static extern int OpenAt(SafeFileHandle directory, string path, int flags);

    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    [DllImport("libc", EntryPoint = "readlinkat", SetLastError = true, CharSet = CharSet.Ansi,
        BestFitMapping = false, ThrowOnUnmappableChar = true)]
    private static extern nint ReadLinkAt(SafeFileHandle directory, string path, [Out] byte[] buffer, nuint size);
}
