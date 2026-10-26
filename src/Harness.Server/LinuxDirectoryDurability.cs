using System.ComponentModel;
using System.Runtime.InteropServices;

// Shared native directory durability boundary. Callers own path admission and
// publication policy; no descriptor from Synchronize escapes this operation.
internal static class LinuxDirectoryDurability
{
    internal static void Synchronize(string path, string context, bool noFollow = true)
    {
        if (!OperatingSystem.IsLinux())
            throw new PlatformNotSupportedException("Directory durability requires the supported Linux server.");
        // Private metadata directories reject links. A caller can explicitly
        // follow trusted operator-configured ancestors while confirming them.
        var descriptor = OpenDirectory(path, 0x10000 | 0x80000 | (noFollow ? 0x20000 : 0));
        if (descriptor < 0)
            throw new IOException($"{context} could not be opened for durability.", new Win32Exception(Marshal.GetLastPInvokeError()));
        Exception? failure = null;
        try
        {
            if (Fsync(descriptor) != 0)
                failure = new IOException($"{context} sync failed.", new Win32Exception(Marshal.GetLastPInvokeError()));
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

    /// <summary>
    /// syncfs(2) on the filesystem holding <paramref name="path"/>: makes every file written there
    /// durable in one call (a staged tree of thousands of files before its publication rename).
    /// </summary>
    internal static void SynchronizeFileSystem(string path, string context)
    {
        if (!OperatingSystem.IsLinux())
            throw new PlatformNotSupportedException("Directory durability requires the supported Linux server.");
        var descriptor = OpenDirectory(path, 0x10000 | 0x80000 | 0x20000);
        if (descriptor < 0)
            throw new IOException($"{context} could not be opened for durability.", new Win32Exception(Marshal.GetLastPInvokeError()));
        try
        {
            if (SyncFileSystem(descriptor) != 0)
                throw new IOException($"{context} filesystem sync failed.", new Win32Exception(Marshal.GetLastPInvokeError()));
        }
        finally
        {
            _ = Close(descriptor);
        }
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
