using System.ComponentModel;
using System.Runtime.InteropServices;

namespace Harness.StorageHelper;

/// <summary>The few Linux calls .NET does not expose: identity, umask, ownership, links, statx, statfs.</summary>
internal static class Native
{
    private const int AtFdCwd = -100;
    private const int AtSymlinkNoFollow = 0x100;
    // Never let metadata reads of local guard directories synchronise with a remote server.
    private const int AtStatxDontSync = 0x4000;
    private const uint StatxBasicStats = 0x7ff;
    internal const long TmpfsMagic = 0x01021994;
    internal const uint FileTypeMask = 0xf000;
    internal const uint DirectoryType = 0x4000;
    internal const uint SymbolicLinkType = 0xa000;
    internal const int ErrorNotFound = 2;

    internal readonly record struct Metadata(uint Mode, uint UserId, uint GroupId, uint LinkCount)
    {
        internal bool IsDirectory => (Mode & FileTypeMask) == DirectoryType;
        internal bool IsSymbolicLink => (Mode & FileTypeMask) == SymbolicLinkType;
        internal uint Permissions => Mode & 0xfff;
    }

    internal static uint EffectiveUserId => geteuid();

    internal static void SetUmask(uint mask) => umask(mask);

    /// <summary>lstat-equivalent; null when the path does not exist.</summary>
    internal static Metadata? TryGetMetadata(string path)
    {
        var buffer = new byte[256];
        if (statx(AtFdCwd, path, AtSymlinkNoFollow | AtStatxDontSync, StatxBasicStats, buffer) != 0)
        {
            var error = Marshal.GetLastPInvokeError();
            if (error == ErrorNotFound) return null;
            throw Failure($"Could not inspect {path}", error);
        }
        // struct statx: stx_nlink @16, stx_uid @20, stx_gid @24, stx_mode @28 (u16).
        return new(BitConverter.ToUInt16(buffer, 28), BitConverter.ToUInt32(buffer, 20),
            BitConverter.ToUInt32(buffer, 24), BitConverter.ToUInt32(buffer, 16));
    }

    internal static long FileSystemType(string path)
    {
        // struct statfs starts with f_type (__fsword_t, 64-bit on every 64-bit Linux ABI).
        var buffer = new byte[256];
        if (statfs(path, buffer) != 0) throw Failure($"Could not inspect the filesystem of {path}", Marshal.GetLastPInvokeError());
        return BitConverter.ToInt64(buffer, 0);
    }

    internal static void ChangeOwner(string path, int userId, int groupId)
    {
        if (fchownat(AtFdCwd, path, userId, groupId, AtSymlinkNoFollow) != 0)
            throw Failure($"Could not change the owner of {path}", Marshal.GetLastPInvokeError());
    }

    internal static void MakeDirectory(string path, uint mode)
    {
        if (mkdir(path, mode) != 0) throw Failure($"Could not create {path}", Marshal.GetLastPInvokeError());
    }

    internal static void RemoveDirectory(string path)
    {
        if (rmdir(path) != 0) throw Failure($"Could not remove {path}", Marshal.GetLastPInvokeError());
    }

    /// <summary>Creates a hard link; false with the errno when the filesystem refuses it.</summary>
    internal static bool TryLink(string existing, string created, out int error)
    {
        if (link(existing, created) == 0) { error = 0; return true; }
        error = Marshal.GetLastPInvokeError();
        return false;
    }

    private static IOException Failure(string message, int error) =>
        new($"{message}: {new Win32Exception(error).Message} (errno {error}).");

    [DllImport("libc", SetLastError = true)]
    private static extern uint geteuid();

    [DllImport("libc", SetLastError = true)]
    private static extern uint umask(uint mask);

    [DllImport("libc", SetLastError = true, CharSet = CharSet.Ansi, BestFitMapping = false, ThrowOnUnmappableChar = true)]
    private static extern int statx(int directory, string path, int flags, uint mask, byte[] buffer);

    [DllImport("libc", SetLastError = true, CharSet = CharSet.Ansi, BestFitMapping = false, ThrowOnUnmappableChar = true)]
    private static extern int statfs(string path, byte[] buffer);

    [DllImport("libc", SetLastError = true, CharSet = CharSet.Ansi, BestFitMapping = false, ThrowOnUnmappableChar = true)]
    private static extern int fchownat(int directory, string path, int owner, int group, int flags);

    [DllImport("libc", SetLastError = true, CharSet = CharSet.Ansi, BestFitMapping = false, ThrowOnUnmappableChar = true)]
    private static extern int mkdir(string path, uint mode);

    [DllImport("libc", SetLastError = true, CharSet = CharSet.Ansi, BestFitMapping = false, ThrowOnUnmappableChar = true)]
    private static extern int rmdir(string path);

    [DllImport("libc", SetLastError = true, CharSet = CharSet.Ansi, BestFitMapping = false, ThrowOnUnmappableChar = true)]
    private static extern int link(string existing, string created);
}
