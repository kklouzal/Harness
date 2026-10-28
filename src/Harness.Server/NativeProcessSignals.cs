using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;

/// <summary>
/// Stops a native provider process tree (Codex app-server and its version probe, Claude Code)
/// through pinned process handles, never by numeric PID. Core runs as PID 1, where .NET reaps
/// exited children with <c>waitpid(-1)</c> before <see cref="Process.HasExited"/> publishes the
/// exit, so the PID of an exited child can already name an unrelated process
/// (<see cref="StartedProcessSignals"/>).
/// <para>
/// Native argv cannot carry a unique token, so every launch is stamped with a fresh identity in
/// its environment (<see cref="Stamp"/>). The root is pinned, its initial environment is read and
/// the pinned process is then confirmed alive, so the environment read was its own and must hold
/// that identity. Descendants follow <see cref="Process.Kill(bool)"/>'s tree semantics: a process
/// is a child when, after pinning it, its parent PID names a pinned process that is confirmed alive
/// after that read (a live process's PID cannot be reused). Every pinned member is then sent
/// SIGKILL through its own handle. Children forked after the scan are not covered, as with
/// <see cref="Process.Kill(bool)"/>.
/// </para>
/// </summary>
internal static class NativeProcessSignals
{
    internal const string IdentityVariable = "HARNESS_NATIVE_PROCESS_IDENTITY";
    private const int MaxEnvironmentBytes = 1 << 20;
    private const int MaxTreeDepth = 64;

    internal static void Stamp(ProcessStartInfo start) =>
        start.Environment[IdentityVariable] = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));

    /// <summary>
    /// Kills the started process and its descendants. False when the started process has already
    /// exited (its PID gone, reused or a zombie), in which case nothing is signaled.
    /// </summary>
    internal static bool KillTree(Process process)
    {
        if (!process.StartInfo.Environment.TryGetValue(IdentityVariable, out var identity) || string.IsNullOrEmpty(identity))
            throw new InvalidOperationException("A native provider process was started without its signal identity.");
        return KillTree(process.Id, identity);
    }

    internal static bool KillTree(int processId, string identity)
    {
        var pinned = new Dictionary<int, SafeFileHandle>();
        try
        {
            var root = StartedProcessSignals.Pin(processId);
            if (root is null) return false;
            pinned.Add(processId, root);
            var environment = ReadEnvironment(processId, root);
            if (!StartedProcessSignals.IsAlive(root) || environment is null || !HasEntry(environment, IdentityVariable + "=" + identity))
                return false;
            var frontier = new List<int> { processId };
            for (var depth = 0; frontier.Count != 0 && depth < MaxTreeDepth; depth++)
                frontier = PinChildren(frontier, pinned);
            // The root first: it can no longer fork while its pinned descendants are stopped.
            _ = StartedProcessSignals.Signal(root, StartedProcessSignals.SigKill);
            foreach (var (id, handle) in pinned)
                if (id != processId) _ = StartedProcessSignals.Signal(handle, StartedProcessSignals.SigKill);
            return true;
        }
        finally
        {
            foreach (var handle in pinned.Values) handle.Dispose();
        }
    }

    // Pins every live child of a frontier process; a child whose parent exited during the scan is
    // dropped because its parent PID then proves nothing.
    private static List<int> PinChildren(List<int> parents, Dictionary<int, SafeFileHandle> pinned)
    {
        var parentSet = parents.ToHashSet();
        var found = new List<(int Id, int Parent, SafeFileHandle Handle)>();
        try
        {
            foreach (var directory in Directory.EnumerateDirectories("/proc"))
            {
                if (!int.TryParse(Path.GetFileName(directory), out var id) || id <= 0 || pinned.ContainsKey(id)) continue;
                var handle = StartedProcessSignals.Pin(id);
                if (handle is null) continue;
                var parent = ReadParent(id);
                if (parent is int value && parentSet.Contains(value) && StartedProcessSignals.IsAlive(handle))
                    found.Add((id, value, handle));
                else handle.Dispose();
            }
            var next = new List<int>();
            foreach (var (id, parent, handle) in found)
            {
                if (StartedProcessSignals.IsAlive(pinned[parent]) && pinned.TryAdd(id, handle)) next.Add(id);
                else handle.Dispose();
            }
            found.Clear();
            return next;
        }
        finally
        {
            foreach (var (_, _, handle) in found) handle.Dispose();
        }
    }

    // Reading another process's environment needs ptrace read access, which the kernel can
    // refuse transiently while that process execs or exits. A refusal proves nothing: retry
    // briefly, report an exited process as such, and fail only for a live, refusing process.
    private static byte[]? ReadEnvironment(int processId, SafeFileHandle root)
    {
        for (var attempt = 0; ; attempt++)
        {
            try { return ReadBounded($"/proc/{processId}/environ", MaxEnvironmentBytes); }
            catch (UnauthorizedAccessException) when (attempt < 20)
            {
                if (!StartedProcessSignals.IsAlive(root)) return null;
                Thread.Sleep(5);
            }
        }
    }

    // /proc/<pid>/stat is "pid (comm) state ppid ..."; comm may itself contain spaces or ')'.
    private static int? ReadParent(int processId)
    {
        var stat = ReadBounded($"/proc/{processId}/stat", 4096);
        if (stat is null) return null;
        var text = Encoding.ASCII.GetString(stat);
        var close = text.LastIndexOf(')');
        if (close < 0) return null;
        var fields = text[(close + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return fields.Length > 1 && int.TryParse(fields[1], out var parent) ? parent : null;
    }

    private static bool HasEntry(byte[] environment, string entry)
    {
        var expected = Encoding.UTF8.GetBytes(entry);
        foreach (var range in environment.AsSpan().Split((byte)0))
            if (environment.AsSpan(range).SequenceEqual(expected)) return true;
        return false;
    }

    // Null when the process is gone. A file longer than the limit is cut there.
    private static byte[]? ReadBounded(string path, int limit)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, bufferSize: 1);
            var buffer = new byte[limit];
            var total = 0;
            int read;
            while (total < limit && (read = stream.Read(buffer, total, limit - total)) > 0) total += read;
            return buffer[..total];
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException
                                          || exception is IOException { HResult: 3 or 2 })
        {
            return null;
        }
    }
}
