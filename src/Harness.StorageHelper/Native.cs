using System.ComponentModel;
using System.Runtime.InteropServices;
using Harness.Storage;
using Microsoft.Win32.SafeHandles;

namespace Harness.StorageHelper;

/// <summary>The few Linux calls .NET does not expose: identity, umask, ownership, descriptor-relative directories, links, statx, statfs.</summary>
internal static class Native
{
    private const int AtFdCwd = -100;
    private const int AtSymlinkNoFollow = 0x100;
    private const int AtRemoveDirectory = 0x200;
    private const int AtEmptyPath = 0x1000;
    private static readonly int OpenReadOnlyDirectoryNoFollow =
        LinuxOpenFlags.Directory | LinuxOpenFlags.NoFollow | LinuxOpenFlags.CloseOnExec;
    // Never let metadata reads of local guard directories synchronise with a remote server.
    private const int AtStatxDontSync = 0x4000;
    private const uint StatxBasicStats = 0x7ff;
    internal const long TmpfsMagic = 0x01021994;
    internal const uint FileTypeMask = 0xf000;
    internal const uint DirectoryType = 0x4000;
    internal const uint SymbolicLinkType = 0xa000;
    internal const int ErrorNotPermitted = 1;
    internal const int ErrorNotFound = 2;
    internal const int ErrorAccessDenied = 13;
    internal const int ErrorExists = 17;
    internal const int ErrorNotSupported = 95; // EOPNOTSUPP, which is also ENOTSUP on Linux
    private const int ErrorInvalidArgument = 22;
    private const uint RenameNoReplace = 0x01;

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

    /// <summary>
    /// lstat of <paramref name="name"/> relative to <paramref name="directory"/>; null when absent. <paramref name="synchronize"/> asks a
    /// remote server, as stat does, where by default the client's cached attributes answer.
    /// </summary>
    internal static Metadata? TryGetMetadataAt(SafeFileHandle? directory, string name, bool synchronize = false)
    {
        var buffer = new byte[256];
        if (statx(Descriptor(directory), name, AtSymlinkNoFollow | (synchronize ? 0 : AtStatxDontSync), StatxBasicStats, buffer) != 0)
        {
            var error = Marshal.GetLastPInvokeError();
            if (error == ErrorNotFound) return null;
            throw Failure($"Could not inspect {name}", error);
        }
        return Parse(buffer);
    }

    /// <summary>fstat of an open descriptor.</summary>
    internal static Metadata GetMetadata(SafeFileHandle handle, bool synchronize = false)
    {
        var buffer = new byte[256];
        if (statx(Descriptor(handle), "", AtEmptyPath | (synchronize ? 0 : AtStatxDontSync), StatxBasicStats, buffer) != 0)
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

    // openat2 resolve flags (linux/openat2.h): no other mount, no symbolic link at any step, nothing above the directory.
    private const ulong ResolveNoCrossing = 0x01 | 0x04 | 0x08; // RESOLVE_NO_XDEV|RESOLVE_NO_SYMLINKS|RESOLVE_BENEATH
    private const ulong ResolveNoSymbolicLinks = 0x04;
    private const long OpenAt2SystemCall = 437; // The same number on every Linux architecture.
    internal const int OpenReadOnly = 0;
    internal const int OpenWriteOnly = LinuxOpenFlags.WriteOnly;
    internal const int OpenCreateExclusive = LinuxOpenFlags.Create | LinuxOpenFlags.Exclusive;
    internal static readonly int OpenDirectoryFlag = LinuxOpenFlags.Directory;
    private const int OpenCloseOnExec = LinuxOpenFlags.CloseOnExec;

    [StructLayout(LayoutKind.Sequential)]
    private struct OpenHow
    {
        internal ulong Flags;
        internal ulong Mode;
        internal ulong Resolve;
    }

    /// <summary>
    /// Opens <paramref name="name"/> beneath <paramref name="directory"/> on its own mount, following no symbolic link anywhere on the
    /// way (openat2). For anything a remote server answers: its links and referrals resolve in this process's namespace, not the share's.
    /// Without a directory, the whole absolute path must be free of links. Null with the errno when the kernel refuses.
    /// </summary>
    internal static SafeFileHandle? TryOpenBeneath(SafeFileHandle? directory, string name, int flags, uint mode, out int error)
    {
        var how = new OpenHow
        {
            Flags = (ulong)(flags | OpenCloseOnExec),
            Mode = mode,
            Resolve = directory is null ? ResolveNoSymbolicLinks : ResolveNoCrossing
        };
        var descriptor = openat2(OpenAt2SystemCall, Descriptor(directory), name, ref how, (nuint)Marshal.SizeOf<OpenHow>());
        if (descriptor >= 0) { error = 0; return new SafeFileHandle((nint)descriptor, ownsHandle: true); }
        error = Marshal.GetLastPInvokeError();
        return null;
    }

    internal static SafeFileHandle OpenBeneath(SafeFileHandle? directory, string name, int flags, uint mode = 0) =>
        TryOpenBeneath(directory, name, flags, mode, out var error) ?? throw Failure($"Could not open {name}", error);

    /// <summary>renameat of two names in one directory: neither final name is followed.</summary>
    internal static void RenameAt(SafeFileHandle directory, string from, string to)
    {
        if (renameat(Descriptor(directory), from, Descriptor(directory), to) != 0)
            throw Failure($"Could not rename {from}", Marshal.GetLastPInvokeError());
    }

    /// <summary>
    /// renameat2 with RENAME_NOREPLACE of two names in one directory; false when the filesystem refuses the flag (EINVAL: the
    /// Linux NFS client accepts no rename flags), which is when Harness's create-only publication needs a hard link instead.
    /// </summary>
    internal static bool TryRenameNoReplaceAt(SafeFileHandle directory, string from, string to)
    {
        if (renameat2(Descriptor(directory), from, Descriptor(directory), to, RenameNoReplace) == 0) return true;
        var error = Marshal.GetLastPInvokeError();
        if (error == ErrorInvalidArgument) return false;
        throw Failure($"Could not rename {from} without replacing", error);
    }

    /// <summary>symlinkat; false when the filesystem refuses it.</summary>
    internal static bool TrySymbolicLinkAt(string target, SafeFileHandle directory, string name) =>
        symlinkat(target, Descriptor(directory), name) == 0;

    internal static string? TryReadLinkAt(SafeFileHandle directory, string name)
    {
        var buffer = new byte[4096];
        var length = readlinkat(Descriptor(directory), name, buffer, (nuint)buffer.Length);
        return length < 0 ? null : System.Text.Encoding.UTF8.GetString(buffer, 0, (int)length);
    }

    /// <summary>A hard link of one name to another in the same directory (linkat with no follow); false when the filesystem refuses it.</summary>
    internal static bool TryLinkAt(SafeFileHandle directory, string existing, string created) =>
        linkat(Descriptor(directory), existing, Descriptor(directory), created, 0) == 0;

    internal static void SetMode(SafeFileHandle handle, uint mode)
    {
        if (fchmod(Descriptor(handle), mode) != 0)
            throw Failure("Could not change the mode of an open file", Marshal.GetLastPInvokeError());
    }

    /// <summary>unlinkat of a file or link (never followed); false when it was already absent.</summary>
    internal static bool TryRemoveFileAt(SafeFileHandle directory, string name)
    {
        if (unlinkat(Descriptor(directory), name, 0) == 0) return true;
        var error = Marshal.GetLastPInvokeError();
        if (error == ErrorNotFound) return false;
        throw Failure($"Could not remove {name}", error);
    }

    // The errno is also the exception's HResult, for the callers that tell one refusal from other failures.
    private static IOException Failure(string message, int error) =>
        new($"{message}: {new Win32Exception(error).Message} (errno {error}).", error);

    [DllImport("libc", EntryPoint = "syscall", SetLastError = true, CharSet = CharSet.Ansi, BestFitMapping = false, ThrowOnUnmappableChar = true)]
    private static extern long openat2(long number, int directory, string path, ref OpenHow how, nuint size);

    [DllImport("libc", SetLastError = true, CharSet = CharSet.Ansi, BestFitMapping = false, ThrowOnUnmappableChar = true)]
    private static extern int renameat(int fromDirectory, string from, int toDirectory, string to);

    [DllImport("libc", SetLastError = true, CharSet = CharSet.Ansi, BestFitMapping = false, ThrowOnUnmappableChar = true)]
    private static extern int renameat2(int fromDirectory, string from, int toDirectory, string to, uint flags);

    [DllImport("libc", SetLastError = true, CharSet = CharSet.Ansi, BestFitMapping = false, ThrowOnUnmappableChar = true)]
    private static extern int symlinkat(string target, int directory, string path);

    [DllImport("libc", SetLastError = true, CharSet = CharSet.Ansi, BestFitMapping = false, ThrowOnUnmappableChar = true)]
    private static extern nint readlinkat(int directory, string path, byte[] buffer, nuint size);

    [DllImport("libc", SetLastError = true, CharSet = CharSet.Ansi, BestFitMapping = false, ThrowOnUnmappableChar = true)]
    private static extern int linkat(int fromDirectory, string from, int toDirectory, string to, int flags);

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
}
