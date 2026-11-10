using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

/// <summary>
/// Signals a process this runtime started through a pinned Linux process handle (pidfd), never
/// by numeric PID. A PID names whatever process holds it when the signal is delivered, and the
/// execution runtime runs as PID 1, where .NET reaps every exited child with <c>waitpid(-1)</c>
/// before <see cref="Process.HasExited"/> publishes the exit: the PID of an exited child can
/// already belong to an unrelated process while the child still looks alive.
/// <para>
/// The handle is opened from the PID and then proved to pin the started process: its command line
/// is read and the pinned process is then confirmed alive, so the line read was its own, and that
/// line must equal the started argv exactly. Every trusted-launcher argv carries a fresh
/// <c>--identity</c> token (<see cref="ExecSandbox"/>), so no other process has that line unless a
/// sandboxed process copies it from /proc, and signaling such a copy reaches only that process.
/// Requires Linux 5.3 (pidfd_open), below the runtime's openat2 (5.6) minimum.
/// </para>
/// </summary>
internal static class StartedProcessSignals
{
    internal const int SigTerm = 15;
    internal const int SigKill = 9;

    internal enum Outcome { Delivered, Exited }

    private const long PidfdSendSignalSystemCall = 424;
    private const long PidfdOpenSystemCall = 434;
    private const int NoSuchProcess = 3;
    private const int NotFound = 2;

    /// <summary>
    /// Delivers <paramref name="signal"/> to the started process if it is still that process;
    /// <see cref="Outcome.Exited"/> when it has exited (its PID gone, reused or a zombie).
    /// Inspection failures other than the process's absence throw: they prove nothing.
    /// </summary>
    internal static Outcome Signal(Process process, int signal) => Signal(process.Id, process.StartInfo, signal);

    internal static Outcome Signal(int processId, ProcessStartInfo started, int signal)
    {
        var (executable, arguments) = ExpectedCommandLine(started);
        using var handle = Open(processId);
        if (handle is null) return Outcome.Exited;
        var limit = Math.Max(executable.Length + 1 + arguments.Length + 1, OwnCommandLine.Length + 1);
        var deadline = Stopwatch.GetTimestamp() + Stopwatch.Frequency * (long)ExecCompletionLimit.TotalSeconds;
        while (true)
        {
            var actual = ReadCommandLine(processId, limit);
            if (!Send(handle, 0)) return Outcome.Exited;
            if (actual is null) return Outcome.Exited;
            switch (Identify(actual, started.FileName, executable, arguments, () => Running(handle), () => ParentOf(processId)))
            {
                case Identity.Started:
                    return Send(handle, signal) ? Outcome.Delivered : Outcome.Exited;
                case Identity.Other:
                    return Outcome.Exited;
            }
            if (Stopwatch.GetTimestamp() > deadline)
                throw new IOException($"Process {processId} did not finish starting within {ExecCompletionLimit.TotalSeconds:0} s; its identity is unproved.");
            Thread.Sleep(1);
        }
    }

    internal enum Identity { Started, Other, Starting }

    /// <summary>
    /// What a PID's command line says about the process started with that argv. Process.Start returns once the child's
    /// exec has begun, not finished: until then the live child shows this runtime's own command line (not yet exec'd) or
    /// an empty one (new image, argv not yet mapped), and its identity is undecided, not disproved. Only a live child of
    /// this process can be in that state: a zombie's line is empty too and a signal to it still succeeds, so its
    /// terminated handle tells it apart, and any other process with an empty line (a kernel thread holding a reused
    /// PID) or this runtime's line is simply not the started one. Any other line is another process.
    /// </summary>
    internal static Identity Identify(ReadOnlySpan<byte> actual, string fileName, ReadOnlySpan<byte> executable,
        ReadOnlySpan<byte> arguments, Func<bool> running, Func<int?> parent)
    {
        if (Matches(actual, fileName, executable, arguments)) return Identity.Started;
        if (actual.Length != 0 && !actual.SequenceEqual(OwnCommandLine)) return Identity.Other;
        if (!running()) return Identity.Other;
        return parent() == Environment.ProcessId ? Identity.Starting : Identity.Other;
    }

    // The parent PID from /proc/<pid>/stat (after the parenthesized name, which may itself contain ") "); null when gone.
    private static int? ParentOf(int processId)
    {
        var stat = ReadProcFile($"/proc/{processId}/stat", 4096);
        if (stat is null) return null;
        var text = System.Text.Encoding.ASCII.GetString(stat);
        var fields = text[(text.LastIndexOf(')') + 2)..].Split(' ');
        return fields.Length > 1 && int.TryParse(fields[1], out var parent) ? parent : null;
    }

    // A started child finishes its exec in microseconds; this bounds a stall, after which nothing is proved.
    private static readonly TimeSpan ExecCompletionLimit = TimeSpan.FromSeconds(10);

    // What a child shows between fork and exec: a copy of this process's command line.
    private static readonly byte[] OwnCommandLine = ReadProcFile("/proc/self/cmdline", 1 << 20) ?? [];

    /// <summary>
    /// Stops the process group led by a process Harness did not start but has identified (a
    /// direct <c>playwright-cli</c> daemon, which leads its own session and group). The leader is
    /// pinned first and <paramref name="isLeader"/> must then still recognize the PID; members
    /// are pinned and their group read while the pinned leader is confirmed alive afterwards, so
    /// the group number still named that leader's group (a live leader's PID, and so its group
    /// ID, cannot be reused). Members are signaled only through their own handles, in rounds that
    /// also pick up children forked meanwhile: TERM, then KILL after <paramref name="grace"/>.
    /// True when the leader is gone (exited or no longer recognized) and every pinned member has
    /// exited; false when that cannot be confirmed.
    /// </summary>
    internal static async Task<bool> TerminateIdentifiedGroupAsync(int leaderId, Func<int, bool> isLeader, TimeSpan grace)
    {
        var members = new Dictionary<int, SafeFileHandle>();
        try
        {
            using (var leader = Open(leaderId))
            {
                if (leader is null || !isLeader(leaderId) || !Send(leader, 0)) return true;
                foreach (var signal in new[] { SigTerm, SigKill })
                {
                    var deadline = Stopwatch.GetTimestamp() + (long)(grace.TotalSeconds * Stopwatch.Frequency);
                    while (true)
                    {
                        // Once the leader is gone, new members can no longer be proved; the
                        // already pinned ones are still followed through their handles.
                        if (Running(leader)) _ = PinMembers(leaderId, leader, members);
                        foreach (var member in members.Values)
                            if (Running(member)) _ = Send(member, signal);
                        if (!Running(leader) && members.Values.All(member => !Running(member))) return true;
                        if (Stopwatch.GetTimestamp() >= deadline) break;
                        await Task.Delay(TimeSpan.FromMilliseconds(25));
                    }
                }
                return !Running(leader) && members.Values.All(member => !Running(member));
            }
        }
        finally
        {
            foreach (var member in members.Values) member.Dispose();
        }
    }

    // Adds every not yet pinned live member of group `groupId`; false when the pinned leader
    // exited during the scan (membership read then proves nothing about its group).
    private static bool PinMembers(int groupId, SafeFileHandle leader, Dictionary<int, SafeFileHandle> members)
    {
        var found = new List<(int Id, SafeFileHandle Handle)>();
        try
        {
            foreach (var directory in Directory.EnumerateDirectories("/proc"))
            {
                if (!int.TryParse(Path.GetFileName(directory), out var processId) || processId <= 0
                    || members.ContainsKey(processId)) continue;
                var handle = Open(processId);
                if (handle is null) continue;
                var group = GetProcessGroup(processId);
                if (group == groupId && Send(handle, 0)) found.Add((processId, handle));
                else handle.Dispose();
            }
            if (!Running(leader)) return false;
            foreach (var (id, handle) in found) members.Add(id, handle);
            found.Clear();
            return true;
        }
        finally
        {
            foreach (var (_, handle) in found) handle.Dispose();
        }
    }

    // A pidfd becomes readable once its process has terminated (zombies included).
    private static bool Running(SafeFileHandle handle)
    {
        var descriptor = new PollDescriptor { Descriptor = handle.DangerousGetHandle().ToInt32(), Events = PollIn };
        var ready = Poll(ref descriptor, 1, 0);
        if (ready < 0)
        {
            var error = Marshal.GetLastPInvokeError();
            throw new IOException($"Could not inspect a pinned process handle: {new Win32Exception(error).Message} (errno {error}).");
        }
        return ready == 0;
    }

    private static int GetProcessGroup(int processId)
    {
        var group = GetProcessGroupNative(processId);
        if (group >= 0) return group;
        var error = Marshal.GetLastPInvokeError();
        if (error == NoSuchProcess) return -1;
        throw new IOException($"Could not read the process group of process {processId} (errno {error}).");
    }

    private const short PollIn = 0x1;

    [StructLayout(LayoutKind.Sequential)]
    private struct PollDescriptor
    {
        internal int Descriptor;
        internal short Events;
        internal short ReturnedEvents;
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    [DllImport("libc", EntryPoint = "poll", SetLastError = true)]
    private static extern int Poll(ref PollDescriptor descriptors, nuint count, int timeout);

    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    [DllImport("libc", EntryPoint = "getpgid", SetLastError = true)]
    private static extern int GetProcessGroupNative(int processId);

    // What /proc/<pid>/cmdline reports for the started process: argv[0], then every argument,
    // each NUL-terminated. argv[0] is the executable path; a bare name (development fixtures
    // only; every runtime launch is absolute) is the PATH-resolved path ending in that name.
    internal static (byte[] Executable, byte[] Arguments) ExpectedCommandLine(ProcessStartInfo startInfo)
    {
        if (startInfo.FileName.Length == 0 || startInfo.ArgumentList.Count == 0 && startInfo.Arguments.Length > 0
            || !Path.IsPathFullyQualified(startInfo.FileName) && startInfo.FileName.Contains('/'))
            throw new InvalidOperationException("Stable process signaling requires an executable path or name and an argument list.");
        var arguments = new List<byte>();
        foreach (var argument in startInfo.ArgumentList)
        {
            arguments.AddRange(Encoding.UTF8.GetBytes(argument));
            arguments.Add(0);
        }
        return (Encoding.UTF8.GetBytes(startInfo.FileName), [.. arguments]);
    }

    internal static bool Matches(ReadOnlySpan<byte> actual, string fileName, ReadOnlySpan<byte> executable,
        ReadOnlySpan<byte> arguments)
    {
        var end = actual.IndexOf((byte)0);
        if (end < 0 || !actual[(end + 1)..].SequenceEqual(arguments)) return false;
        var argument0 = actual[..end];
        return argument0.SequenceEqual(executable)
               || !Path.IsPathFullyQualified(fileName) && argument0.Length > executable.Length
               && argument0[^(executable.Length + 1)] == (byte)'/' && argument0.EndsWith(executable);
    }

    /// <summary>
    /// Pins the process now holding <paramref name="processId"/> (null when none). Reads of that
    /// PID's /proc entry made after this and before <see cref="IsAlive"/> returns true describe
    /// the pinned process.
    /// </summary>
    internal static SafeFileHandle? Pin(int processId) => Open(processId);

    internal static bool IsAlive(SafeFileHandle pinned) => Send(pinned, 0);

    /// <summary>Signals a pinned process; false when it has exited.</summary>
    internal static bool Signal(SafeFileHandle pinned, int signal) => Send(pinned, signal);

    private static SafeFileHandle? Open(int processId)
    {
        if (!OperatingSystem.IsLinux())
            throw new PlatformNotSupportedException("Stable process signaling requires Linux process handles.");
        var descriptor = SyscallPidfdOpen(PidfdOpenSystemCall, processId, 0);
        if (descriptor >= 0) return new SafeFileHandle((IntPtr)descriptor, ownsHandle: true);
        var error = Marshal.GetLastPInvokeError();
        if (error == NoSuchProcess) return null;
        throw new IOException($"Could not open a process handle for process {processId}: {new Win32Exception(error).Message} (errno {error}).");
    }

    private static bool Send(SafeFileHandle handle, int signal)
    {
        if (SyscallPidfdSendSignal(PidfdSendSignalSystemCall, handle, signal, IntPtr.Zero, 0) == 0) return true;
        var error = Marshal.GetLastPInvokeError();
        if (error == NoSuchProcess) return false;
        throw new IOException($"Could not signal a pinned process handle: {new Win32Exception(error).Message} (errno {error}).");
    }

    // At most `limit` bytes: a longer line cannot match. Null when the process is gone.
    private static byte[]? ReadCommandLine(int processId, int limit) => ReadProcFile($"/proc/{processId}/cmdline", limit);

    /// <summary>At most <paramref name="limit"/> bytes of a /proc file; null when the process is gone.</summary>
    internal static byte[]? ReadProcFile(string path, int limit)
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
                                          || exception is IOException { HResult: NoSuchProcess or NotFound })
        {
            return null;
        }
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    [DllImport("libc", EntryPoint = "syscall", SetLastError = true)]
    private static extern int SyscallPidfdOpen(long number, int processId, uint flags);

    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    [DllImport("libc", EntryPoint = "syscall", SetLastError = true)]
    private static extern int SyscallPidfdSendSignal(long number, SafeFileHandle handle, int signal, IntPtr info, uint flags);
}
