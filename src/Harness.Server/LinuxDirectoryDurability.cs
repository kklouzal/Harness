using System.ComponentModel;
using System.Runtime.InteropServices;
using Harness.Storage;

// Shared native directory durability boundary. Callers own path admission and
// publication policy; no descriptor from Synchronize escapes this operation.
internal static class LinuxDirectoryDurability
{
    // Private metadata directories reject links. A caller can explicitly
    // follow trusted operator-configured ancestors while confirming them.
    internal static void Synchronize(string path, string context, bool noFollow = true) =>
        OnDirectory(path, context, noFollow, Fsync, "sync");

    /// <summary>
    /// syncfs(2) on the filesystem holding <paramref name="path"/>: makes every file written there
    /// durable in one call (a staged tree of thousands of files before its publication rename).
    /// </summary>
    internal static void SynchronizeFileSystem(string path, string context) =>
        OnDirectory(path, context, noFollow: true, SyncFileSystem, "filesystem sync");

    // A close failure is reported with, never instead of, the operation's own failure.
    private static void OnDirectory(string path, string context, bool noFollow, Func<int, int> operation, string name)
    {
        if (!OperatingSystem.IsLinux())
            throw new PlatformNotSupportedException("Directory durability requires the supported Linux server.");
        var descriptor = OpenDirectory(path,
            LinuxOpenFlags.Directory | LinuxOpenFlags.CloseOnExec | (noFollow ? LinuxOpenFlags.NoFollow : 0));
        if (descriptor < 0)
            throw new IOException($"{context} could not be opened for durability.", new Win32Exception(Marshal.GetLastPInvokeError()));
        Exception? failure = null;
        try
        {
            if (operation(descriptor) != 0)
                failure = new IOException($"{context} {name} failed.", new Win32Exception(Marshal.GetLastPInvokeError()));
        }
        finally
        {
            if (Close(descriptor) != 0)
            {
                var cleanup = new IOException($"{context} close failed.", new Win32Exception(Marshal.GetLastPInvokeError()));
                failure = failure is null ? cleanup : new AggregateException(failure, cleanup);
            }
        }
        if (failure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }

    // OpenPinnedDirectory in the Codex owner also uses this exact ABI. Its
    // caller retains and validates the returned descriptor before adoption.
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    [DllImport("libc", EntryPoint = "open", SetLastError = true, CharSet = CharSet.Ansi, ExactSpelling = true)]
    internal static extern int OpenDirectory([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    [DllImport("libc", EntryPoint = "fsync", SetLastError = true, ExactSpelling = true)]
    private static extern int Fsync(int descriptor);
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    [DllImport("libc", EntryPoint = "syncfs", SetLastError = true, ExactSpelling = true)]
    private static extern int SyncFileSystem(int descriptor);
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    [DllImport("libc", EntryPoint = "close", SetLastError = true, ExactSpelling = true)]
    private static extern int Close(int descriptor);
}
