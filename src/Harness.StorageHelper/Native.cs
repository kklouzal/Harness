using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Harness.StorageHelper;

/// <summary>The few Linux calls .NET does not expose: identity, umask, ownership, descriptor-relative directories, links, statx, statfs.</summary>
internal static class Native
{
    private const int AtFdCwd = -100;
    private const int AtSymlinkNoFollow = 0x100;
    private const int AtRemoveDirectory = 0x200;
    private const int AtEmptyPath = 0x1000;
    private const int OpenReadOnlyDirectoryNoFollow = 0x10000 | 0x20000 | 0x80000; // O_DIRECTORY|O_NOFOLLOW|O_CLOEXEC
    // Never let metadata reads of local guard directories synchronise with a remote server.
    private const int AtStatxDontSync = 0x4000;
    private const uint StatxBasicStats = 0x7ff;
    internal const long TmpfsMagic = 0x01021994;
    internal const uint FileTypeMask = 0xf000;
    internal const uint DirectoryType = 0x4000;
    internal const uint SymbolicLinkType = 0xa000;
    internal const int ErrorNotFound = 2;
    internal const int ErrorExists = 17;

    internal readonly record struct Metadata(uint Mode, uint UserId, uint GroupId, uint LinkCount,
        ulong Inode = 0, uint DeviceMajor = 0, uint DeviceMinor = 0)
    {
        internal bool SameObject(Metadata other) =>
            Inode == other.Inode && DeviceMajor == other.DeviceMajor && DeviceMinor == other.DeviceMinor;
        internal bool IsDirectory => (Mode & FileTypeMask) == DirectoryType;
        internal bool IsSymbolicLink => (Mode & FileTypeMask) == SymbolicLinkType;
        internal uint Permissions => Mode & 0xfff;
    }

    internal static uint EffectiveUserId => geteuid();
    internal static uint EffectiveGroupId => getegid();

    internal static void SetUmask(uint mask) => umask(mask);

    /// <summary>lstat-equivalent; null when the path does not exist.</summary>
    internal static Metadata? TryGetMetadata(string path) => TryGetMetadataAt(null, path);

    /// <summary>lstat of <paramref name="name"/> relative to <paramref name="directory"/>; null when absent.</summary>
    internal static Metadata? TryGetMetadataAt(SafeFileHandle? directory, string name)
    {
        var buffer = new byte[256];
        if (statx(Descriptor(directory), name, AtSymlinkNoFollow | AtStatxDontSync, StatxBasicStats, buffer) != 0)
        {
            var error = Marshal.GetLastPInvokeError();
            if (error == ErrorNotFound) return null;
            throw Failure($"Could not inspect {name}", error);
        }
        return Parse(buffer);
    }

    /// <summary>fstat of an open descriptor.</summary>
    internal static Metadata GetMetadata(SafeFileHandle handle)
    {
        var buffer = new byte[256];
        if (statx(Descriptor(handle), "", AtEmptyPath | AtStatxDontSync, StatxBasicStats, buffer) != 0)
            throw Failure("Could not inspect an open directory", Marshal.GetLastPInvokeError());
        return Parse(buffer);
    }

    // struct statx: stx_nlink @16, stx_uid @20, stx_gid @24, stx_mode @28 (u16), stx_ino @32,
    // stx_dev_major @136, stx_dev_minor @140.
    private static Metadata Parse(byte[] buffer) =>
        new(BitConverter.ToUInt16(buffer, 28), BitConverter.ToUInt32(buffer, 20), BitConverter.ToUInt32(buffer, 24),
            BitConverter.ToUInt32(buffer, 16), BitConverter.ToUInt64(buffer, 32), BitConverter.ToUInt32(buffer, 136),
            BitConverter.ToUInt32(buffer, 140));

    /// <summary>
    /// Opens a directory without following a final symbolic link, relative to
    /// <paramref name="directory"/> (or the working directory for an absolute path).
    /// </summary>
    internal static SafeFileHandle OpenDirectory(SafeFileHandle? directory, string name)
    {
        var descriptor = openat(Descriptor(directory), name, OpenReadOnlyDirectoryNoFollow, 0);
        if (descriptor < 0) throw Failure($"Could not open directory {name}", Marshal.GetLastPInvokeError());
        return new SafeFileHandle(descriptor, ownsHandle: true);
    }

    /// <summary>Sets owner and mode (including the sticky bit) of an open file, never through a path.</summary>
    internal static void SetOwnerAndMode(SafeFileHandle handle, int userId, int groupId, uint mode)
    {
        if (fchown(Descriptor(handle), userId, groupId) != 0)
            throw Failure("Could not change the owner of an open directory", Marshal.GetLastPInvokeError());
        if (fchmod(Descriptor(handle), mode) != 0)
            throw Failure("Could not change the mode of an open directory", Marshal.GetLastPInvokeError());
    }

    /// <summary>mkdirat; false when the name already exists.</summary>
    internal static bool TryMakeDirectoryAt(SafeFileHandle directory, string name, uint mode)
    {
        if (mkdirat(Descriptor(directory), name, mode) == 0) return true;
        var error = Marshal.GetLastPInvokeError();
        if (error == ErrorExists) return false;
        throw Failure($"Could not create {name}", error);
    }

    internal static void RemoveDirectoryAt(SafeFileHandle directory, string name)
    {
        if (unlinkat(Descriptor(directory), name, AtRemoveDirectory) != 0)
            throw Failure($"Could not remove {name}", Marshal.GetLastPInvokeError());
    }

    private static int Descriptor(SafeFileHandle? handle) => handle is null ? AtFdCwd : (int)handle.DangerousGetHandle();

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
    private static extern uint getegid();

    [DllImport("libc", SetLastError = true)]
    private static extern uint umask(uint mask);

    [DllImport("libc", SetLastError = true, CharSet = CharSet.Ansi, BestFitMapping = false, ThrowOnUnmappableChar = true)]
    private static extern int openat(int directory, string path, int flags, uint mode);

    [DllImport("libc", SetLastError = true)]
    private static extern int fchown(int descriptor, int owner, int group);

    [DllImport("libc", SetLastError = true)]
    private static extern int fchmod(int descriptor, uint mode);

    [DllImport("libc", SetLastError = true, CharSet = CharSet.Ansi, BestFitMapping = false, ThrowOnUnmappableChar = true)]
    private static extern int mkdirat(int directory, string path, uint mode);

    [DllImport("libc", SetLastError = true, CharSet = CharSet.Ansi, BestFitMapping = false, ThrowOnUnmappableChar = true)]
    private static extern int unlinkat(int directory, string path, int flags);

    [DllImport("libc", SetLastError = true, CharSet = CharSet.Ansi, BestFitMapping = false, ThrowOnUnmappableChar = true)]
    private static extern int statx(int directory, string path, int flags, uint mask, byte[] buffer);

    [DllImport("libc", SetLastError = true, CharSet = CharSet.Ansi, BestFitMapping = false, ThrowOnUnmappableChar = true)]
    private static extern int statfs(string path, byte[] buffer);

    [DllImport("libc", SetLastError = true, CharSet = CharSet.Ansi, BestFitMapping = false, ThrowOnUnmappableChar = true)]
    private static extern int fchownat(int directory, string path, int owner, int group, int flags);

    [DllImport("libc", SetLastError = true, CharSet = CharSet.Ansi, BestFitMapping = false, ThrowOnUnmappableChar = true)]
    private static extern int link(string existing, string created);
}
