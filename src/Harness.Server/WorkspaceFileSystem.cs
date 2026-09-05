using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

internal static class WorkspaceFileSystem
{
    private const long OpenAt2SystemCall = 437;
    private const int OWriteOnly = 0x01;
    private const int OCreate = 0x40;
    private const int OExclusive = 0x80;
    private const int ONonBlock = 0x800;
    private const int ODirectory = 0x10000;
    private const int ONoFollow = 0x20000;
    private const int OCloexec = 0x80000;
    private const int OPath = 0x200000;
    private const uint RenameNoReplace = 0x01;
    private const int AtRemoveDirectory = 0x200;
    private const int ErrorNotFound = 2;
    private const int ErrorAlreadyExists = 17;
    private const int ErrorDirectoryNotEmpty = 39;
    private const ulong ResolveNoCrossDevice = 0x01;
    private const ulong ResolveNoMagicLinks = 0x02;
    private const ulong ResolveNoSymbolicLinks = 0x04;
    private const ulong ResolveBeneath = 0x08;

    internal static DirectoryHandle OpenParent(
        string workspace,
        string relativePath,
        bool createParents)
    {
        var normalized = NormalizeRelativePath(relativePath, workspace, allowWorkspaceRoot: false);
        var fileName = Path.GetFileName(normalized);
        if (fileName is "" or "." or "..")
            throw new IOException("Workspace file name is invalid.");
        var parent = Path.GetDirectoryName(normalized);
        return new(OpenDirectory(
            workspace, string.IsNullOrEmpty(parent) ? "." : parent, createParents), fileName);
    }

    internal static SafeFileHandle OpenDirectory(
        string workspace,
        string relativePath,
        bool create = false)
    {
        RequireLinux();
        var normalized = NormalizeRelativePath(relativePath, workspace, allowWorkspaceRoot: true);
        var current = OpenWorkspace(workspace);
        if (normalized == ".") return current;

        try
        {
            foreach (var component in normalized.Split(Path.DirectorySeparatorChar))
            {
                SafeFileHandle next;
                try
                {
                    next = OpenAt2Handle(
                        current, component, OPath | ODirectory | OCloexec, mode: 0);
                }
                catch (WorkspaceIOException exception) when (
                    create && exception.NativeErrorCode == ErrorNotFound)
                {
                    if (MkdirAt(current, component, Convert.ToUInt32("777", 8)) != 0)
                    {
                        var error = Marshal.GetLastPInvokeError();
                        if (error != ErrorAlreadyExists)
                            throw NativeIOException("Could not create workspace directory", error);
                    }
                    next = OpenAt2Handle(
                        current, component, OPath | ODirectory | OCloexec, mode: 0);
                }

                current.Dispose();
                current = next;
            }
            return current;
        }
        catch
        {
            current.Dispose();
            throw;
        }
    }

    internal static FileStream OpenFileForRead(string relativePath, string workspace)
    {
        using var parent = OpenParent(workspace, relativePath, createParents: false);
        return parent.OpenFileForRead();
    }

    internal static async Task<CreatedFile> CreateNewFileAsync(
        string relativePath,
        string workspace,
        ReadOnlyMemory<byte> content,
        CancellationToken cancellationToken)
    {
        var parent = OpenParent(workspace, relativePath, createParents: true);
        var temporaryName = $".harness-{Guid.NewGuid():N}.tmp";
        try
        {
            await using (var stream = parent.CreateNewFile(temporaryName))
            {
                await stream.WriteAsync(content, cancellationToken);
                await stream.FlushAsync(cancellationToken);
            }
            parent.Publish(temporaryName, overwrite: false);
            return new CreatedFile(parent);
        }
        catch
        {
            try { parent.TryDeleteFile(temporaryName); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
            parent.Dispose();
            throw;
        }
    }

    internal static void EnsureNewWorkspaceFile(string relativePath, string workspace, ReadOnlySpan<byte> content)
    {
        // Existing files/directories remain entirely user-owned. Publication is create-only
        // as well, covering concurrent creation and dangling symlinks without following them.
        var normalized = NormalizeRelativePath(relativePath, workspace, allowWorkspaceRoot: false);
        var path = Path.Combine(workspace, normalized);
        if (File.Exists(path) || Directory.Exists(path))
            return;
        using var parent = OpenParent(workspace, normalized, createParents: false);
        var temporaryName = $".harness-{Guid.NewGuid():N}.tmp";
        try
        {
            using (var stream = parent.CreateNewFile(temporaryName))
            {
                stream.Write(content);
                stream.Flush();
            }
            try { parent.Publish(temporaryName, overwrite: false); }
            catch (WorkspaceIOException exception) when (exception.NativeErrorCode == ErrorAlreadyExists) { }
        }
        catch
        {
            try { parent.TryDeleteFile(temporaryName); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
            throw;
        }
        parent.TryDeleteFile(temporaryName);
    }

    internal static bool TryDeleteFileAndEmptyParent(string relativePath, string workspace)
    {
        try
        {
            var normalized = NormalizeRelativePath(relativePath, workspace, allowWorkspaceRoot: false);
            using (var parent = OpenParent(workspace, normalized, createParents: false))
                parent.TryDeleteFile(parent.FileName);

            var parentRelative = Path.GetDirectoryName(normalized);
            if (string.IsNullOrEmpty(parentRelative) || parentRelative == ".") return true;
            var parentName = Path.GetFileName(parentRelative);
            var grandparentRelative = Path.GetDirectoryName(parentRelative) ?? ".";
            using var grandparent = new DirectoryHandle(
                OpenDirectory(workspace, grandparentRelative), parentName);
            grandparent.TryDeleteEmptyDirectory(parentName);
            return true;
        }
        catch (WorkspaceIOException exception) when (exception.NativeErrorCode == ErrorNotFound)
        {
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    internal sealed class DirectoryHandle(SafeFileHandle handle, string fileName) : IDisposable
    {
        private readonly SafeFileHandle _handle = handle;

        internal string FileName { get; } = fileName;

        internal FileStream OpenFileForRead() =>
            OpenFile(FileName, flags: ONonBlock | OCloexec, FileAccess.Read);

        internal FileStream CreateNewFile(
            string name,
            int bufferSize = 4096) => OpenFile(
                name, OWriteOnly | OCreate | OExclusive | OCloexec, FileAccess.Write,
                mode: Convert.ToUInt32("666", 8), bufferSize);

        internal bool TargetExists()
        {
            try
            {
                using var stream = OpenFileForRead();
                return true;
            }
            catch (WorkspaceIOException exception) when (exception.NativeErrorCode == ErrorNotFound)
            {
                return false;
            }
        }

        internal bool IsCurrentParent(string workspace, string relativePath)
        {
            try
            {
                using var current = OpenParent(workspace, relativePath, createParents: false);
                return string.Equals(KernelPath(_handle), KernelPath(current._handle),
                    StringComparison.Ordinal);
            }
            catch (IOException)
            {
                return false;
            }
        }

        internal void Publish(string temporaryName, bool overwrite)
        {
            if (RenameAt2(
                    _handle, temporaryName,
                    _handle, FileName,
                    overwrite ? 0 : RenameNoReplace) != 0)
                throw NativeIOException("Could not atomically publish workspace file");
        }

        internal bool TryDeleteFile(string name)
        {
            if (UnlinkAt(_handle, name, flags: 0) == 0) return true;
            var error = Marshal.GetLastPInvokeError();
            if (error == ErrorNotFound) return false;
            throw NativeIOException("Could not delete workspace file", error);
        }

        internal bool TryDeleteEmptyDirectory(string name)
        {
            if (UnlinkAt(_handle, name, AtRemoveDirectory) == 0) return true;
            var error = Marshal.GetLastPInvokeError();
            if (error is ErrorNotFound or ErrorAlreadyExists or ErrorDirectoryNotEmpty) return false;
            throw NativeIOException("Could not delete workspace directory", error);
        }

        internal static void PreserveMode(FileStream source, FileStream destination)
        {
            if (!OperatingSystem.IsLinux()) return;
            var sourcePath = DescriptorPath(source.SafeFileHandle);
            var destinationPath = DescriptorPath(destination.SafeFileHandle);
            File.SetUnixFileMode(destinationPath, File.GetUnixFileMode(sourcePath));
        }

        private FileStream OpenFile(
            string name,
            int flags,
            FileAccess access,
            uint mode = 0,
            int bufferSize = 4096)
        {
            var fileHandle = OpenAt2Handle(_handle, name, flags, mode);
            try
            {
                return new FileStream(fileHandle, access, bufferSize, isAsync: false);
            }
            catch
            {
                fileHandle.Dispose();
                throw;
            }
        }

        public void Dispose() => _handle.Dispose();
    }

    internal sealed class CreatedFile(DirectoryHandle parent) : IDisposable
    {
        private DirectoryHandle? _parent = parent;
        private bool _committed;

        internal void Commit() => _committed = true;

        public void Dispose()
        {
            var parentHandle = Interlocked.Exchange(ref _parent, null);
            if (parentHandle is null) return;
            try
            {
                if (!_committed) parentHandle.TryDeleteFile(parentHandle.FileName);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
            finally
            {
                parentHandle.Dispose();
            }
        }
    }

    private static SafeFileHandle OpenWorkspace(string workspace)
    {
        var fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspace));
        var parentPath = Path.GetDirectoryName(fullPath)
                         ?? throw new IOException("Workspace path has no parent directory.");
        var workspaceName = Path.GetFileName(fullPath);
        using var parent = OpenHandle(parentPath, OPath | ODirectory | OCloexec);
        return OpenAt2Handle(
            parent, workspaceName, OPath | ODirectory | ONoFollow | OCloexec,
            mode: 0, preventMountTraversal: false);
    }

    private static SafeFileHandle OpenHandle(string path, int flags)
    {
        var descriptor = Open(path, flags);
        if (descriptor < 0) throw NativeIOException("Could not open workspace path");
        return new SafeFileHandle((IntPtr)descriptor, ownsHandle: true);
    }

    private static SafeFileHandle OpenAt2Handle(
        SafeFileHandle directory,
        string path,
        int flags,
        uint mode,
        bool preventMountTraversal = true)
    {
        var how = new OpenHow
        {
            Flags = (ulong)flags,
            Mode = mode,
            Resolve = ResolveNoMagicLinks | ResolveNoSymbolicLinks | ResolveBeneath
                      | (preventMountTraversal ? ResolveNoCrossDevice : 0)
        };
        var descriptor = OpenAt2(
            OpenAt2SystemCall,
            directory,
            path,
            ref how,
            (nuint)Marshal.SizeOf<OpenHow>());
        if (descriptor < 0)
            throw NativeIOException("Could not safely open workspace path");
        return new SafeFileHandle((IntPtr)descriptor, ownsHandle: true);
    }

    private static string NormalizeRelativePath(
        string relativePath,
        string workspace,
        bool allowWorkspaceRoot)
    {
        if (string.IsNullOrWhiteSpace(relativePath) || Path.IsPathFullyQualified(relativePath))
            throw new IOException("Workspace path must be nonempty and relative.");
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspace));
        var candidate = Path.GetFullPath(Path.Combine(root, relativePath));
        var prefix = root + Path.DirectorySeparatorChar;
        if (!candidate.StartsWith(prefix, StringComparison.Ordinal)
            && (!allowWorkspaceRoot || !string.Equals(candidate, root, StringComparison.Ordinal)))
            throw new IOException("Workspace path escaped its configured root.");
        return Path.GetRelativePath(root, candidate);
    }

    private static string KernelPath(SafeFileHandle handle) =>
        new FileInfo(DescriptorPath(handle)).LinkTarget ?? string.Empty;

    private static string DescriptorPath(SafeFileHandle handle) =>
        $"/proc/self/fd/{Descriptor(handle)}";

    private static int Descriptor(SafeFileHandle handle) => handle.DangerousGetHandle().ToInt32();

    private static void RequireLinux()
    {
        if (!OperatingSystem.IsLinux())
            throw new PlatformNotSupportedException(
                "Workspace file access requires Linux openat2 path confinement.");
    }

    private static WorkspaceIOException NativeIOException(string operation) =>
        NativeIOException(operation, Marshal.GetLastPInvokeError());

    private static WorkspaceIOException NativeIOException(string operation, int error) =>
        new($"{operation}: {new Win32Exception(error).Message} (errno {error}).", error);

    private sealed class WorkspaceIOException(string message, int nativeErrorCode)
        : IOException(message)
    {
        internal int NativeErrorCode { get; } = nativeErrorCode;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct OpenHow
    {
        internal ulong Flags;
        internal ulong Mode;
        internal ulong Resolve;
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    [DllImport("libc", EntryPoint = "open", SetLastError = true, CharSet = CharSet.Ansi,
        BestFitMapping = false, ThrowOnUnmappableChar = true)]
    private static extern int Open(string path, int flags);

    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    [DllImport("libc", EntryPoint = "syscall", SetLastError = true, CharSet = CharSet.Ansi,
        BestFitMapping = false, ThrowOnUnmappableChar = true)]
    private static extern int OpenAt2(
        long number,
        SafeFileHandle directoryFileDescriptor,
        string path,
        ref OpenHow how,
        nuint size);

    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    [DllImport("libc", EntryPoint = "mkdirat", SetLastError = true, CharSet = CharSet.Ansi,
        BestFitMapping = false, ThrowOnUnmappableChar = true)]
    private static extern int MkdirAt(
        SafeFileHandle directoryFileDescriptor,
        string path,
        uint mode);

    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    [DllImport("libc", EntryPoint = "renameat2", SetLastError = true, CharSet = CharSet.Ansi,
        BestFitMapping = false, ThrowOnUnmappableChar = true)]
    private static extern int RenameAt2(
        SafeFileHandle oldDirectoryFileDescriptor,
        string oldPath,
        SafeFileHandle newDirectoryFileDescriptor,
        string newPath,
        uint flags);

    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    [DllImport("libc", EntryPoint = "unlinkat", SetLastError = true, CharSet = CharSet.Ansi,
        BestFitMapping = false, ThrowOnUnmappableChar = true)]
    private static extern int UnlinkAt(
        SafeFileHandle directoryFileDescriptor,
        string path,
        int flags);
}
