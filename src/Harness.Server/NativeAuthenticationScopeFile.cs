using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text.Json;
using Harness.Storage;
using Microsoft.Win32.SafeHandles;

/// <summary>
/// A native home's durable authentication record: one small private file, atomically replaced and synced, read only
/// through pinned no-follow descriptors. No CLI credential file is read or changed here. The record precedes any native
/// login, so an interruption between native persistence and the commit cannot attach an earlier account's state.
/// </summary>
internal sealed class NativeAuthenticationScopeFile
{
    internal const int MaximumBytes = 1_024;
    private readonly string _home;
    private readonly string _label;
    private readonly string _directory;
    private readonly Action<string> _synchronizeDirectory;

    internal NativeAuthenticationScopeFile(string homePath, string label, Action<string>? synchronizeDirectory = null)
    {
        _home = homePath;
        _label = label;
        _directory = Path.Combine(Path.GetFullPath(homePath), ".harness");
        _synchronizeDirectory = synchronizeDirectory ?? (path => LinuxDirectoryDurability.Synchronize(path, $"{label} metadata directory"));
    }

    internal string FilePath => Path.Combine(_directory, "authentication-scope.json");

    internal async Task PublishAsync(byte[] bytes)
    {
        string? temporary = null;
        Exception? primary = null;
        try
        {
            CheckLinks();
            if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException($"Persistent {_label} authentication requires the supported Linux host.");
            if (!Directory.Exists(_home)) throw new IOException($"The preexisting private {_label} home is unavailable.");
            const UnixFileMode privateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
            if (!Directory.Exists(_directory))
            {
                Directory.CreateDirectory(_directory, privateMode);
                // A setgid home makes the new directory 02700; Harness's own directory is set to exactly 0700.
                File.SetUnixFileMode(_directory, privateMode);
            }
            if (!WorkspaceFileSystem.IsOwnerOnlyDirectoryMode((uint)File.GetUnixFileMode(_directory)))
                throw new IOException($"{_label} authentication scope directory must have mode 0700.");
            // Also persist creation of the metadata directory in the preexisting
            // private home before any native credential write is admitted.
            _synchronizeDirectory(Path.GetDirectoryName(_directory)!);
            temporary = Path.Combine(_directory, $".authentication-scope.{Guid.NewGuid():N}.tmp");
            await using (var stream = new FileStream(temporary, new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
                Options = FileOptions.Asynchronous | FileOptions.WriteThrough,
                UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
            }))
            {
                await stream.WriteAsync(bytes);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, FilePath, overwrite: true);
            temporary = null;
            _synchronizeDirectory(_directory);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or AggregateException)
        {
            primary = exception;
            throw;
        }
        finally
        {
            if (temporary is not null)
            {
                try { File.Delete(temporary); }
                catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException)
                {
                    throw new AggregateException($"{_label} authentication scope temporary-file cleanup failed.",
                        primary is null ? [cleanup] : [primary, cleanup]);
                }
            }
        }
    }

    private void CheckLinks()
    {
        if (new DirectoryInfo(_directory).LinkTarget is not null || new FileInfo(FilePath).LinkTarget is not null)
            throw new IOException($"{_label} authentication scope metadata must not use symbolic links.");
    }

    internal FileStream OpenRead()
    {
        const int commonFlags = LinuxOpenFlags.CloseOnExec | LinuxOpenFlags.NonBlock;
        var directoryFlags = LinuxOpenFlags.Directory | LinuxOpenFlags.NoFollow | commonFlags;
        using var home = OpenPinnedDirectory(_home, directoryFlags);
        var directoryDescriptor = OpenAt(home, ".harness", directoryFlags);
        if (directoryDescriptor < 0)
        {
            var error = Marshal.GetLastPInvokeError();
            if (error == 2) throw new DirectoryNotFoundException($"{_label} scope directory does not exist.");
            throw new IOException($"{_label} scope directory could not be safely opened.", new Win32Exception(error));
        }
        using var directory = new SafeFileHandle((IntPtr)directoryDescriptor, ownsHandle: true);
        RequireTypeOwnerMode(directory, 0x4000);
        var fileDescriptor = OpenAt(directory, "authentication-scope.json", LinuxOpenFlags.NoFollow | commonFlags);
        if (fileDescriptor < 0)
        {
            var error = Marshal.GetLastPInvokeError();
            if (error == 2) throw new FileNotFoundException($"{_label} scope file does not exist.");
            throw new IOException($"{_label} scope file could not be safely opened.", new Win32Exception(error));
        }
        var file = new SafeFileHandle((IntPtr)fileDescriptor, ownsHandle: true);
        try
        {
            // O_NONBLOCK prevents FIFO admission from hanging; statx pins the
            // exact opened object before any read. ReadAsync on this regular
            // file uses the supported FileStream scheduling implementation.
            RequireTypeOwnerMode(file, 0x8000, 0x180);
            return new FileStream(file, FileAccess.Read, MaximumBytes, isAsync: false);
        }
        catch { file.Dispose(); throw; }
    }

    /// <summary>The record's bytes, read through the pinned descriptors, or null when none was ever written.</summary>
    internal ReadOnlyMemory<byte>? ReadBounded()
    {
        try
        {
            using var stream = OpenRead();
            if (stream.Length > MaximumBytes) throw new JsonException("Scope metadata exceeds its bound.");
            var bytes = new byte[MaximumBytes + 1];
            var length = stream.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false);
            if (length > MaximumBytes) throw new JsonException("Scope metadata exceeds its bound.");
            return bytes.AsMemory(0, length);
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException) { return null; }
    }

    private SafeFileHandle OpenPinnedDirectory(string path, int flags)
    {
        var descriptor = LinuxDirectoryDurability.OpenDirectory(path, flags);
        if (descriptor < 0)
        {
            var error = Marshal.GetLastPInvokeError();
            if (error == 2) throw new DirectoryNotFoundException($"{_label} home does not exist.");
            throw new IOException($"{_label} home could not be safely opened.", new Win32Exception(error));
        }
        var handle = new SafeFileHandle((IntPtr)descriptor, ownsHandle: true);
        try { RequireTypeOwnerMode(handle, 0x4000); return handle; }
        catch { handle.Dispose(); throw; }
    }

    // A directory must be owner-only 0700 (S_ISGID allowed); a regular file must have exactly filePermissions.
    private void RequireTypeOwnerMode(SafeFileHandle handle, ushort type, ushort filePermissions = 0)
    {
        const uint fields = 0x0001 | 0x0002 | 0x0008;
        if (Statx(handle, "", 0x1000, fields, out var metadata) != 0)
            throw new IOException($"{_label} metadata object could not be verified.", new Win32Exception(Marshal.GetLastPInvokeError()));
        if ((metadata.Mask & fields) != fields || (metadata.Mode & 0xf000) != type
            || (type == 0x4000 ? !WorkspaceFileSystem.IsOwnerOnlyDirectoryMode(metadata.Mode) : (metadata.Mode & 0x0fff) != filePermissions)
            || metadata.Uid != GetEffectiveUserId())
            throw new IOException($"{_label} metadata requires the owned private directory and regular file.");
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    [DllImport("libc", EntryPoint = "openat", SetLastError = true, CharSet = CharSet.Ansi, ExactSpelling = true)]
    private static extern int OpenAt(SafeFileHandle directory, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, int flags);
    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct FileMetadata
    {
        [FieldOffset(0)] internal uint Mask;
        [FieldOffset(20)] internal uint Uid;
        [FieldOffset(28)] internal ushort Mode;
    }
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    [DllImport("libc", EntryPoint = "statx", SetLastError = true, CharSet = CharSet.Ansi, ExactSpelling = true)]
    private static extern int Statx(SafeFileHandle descriptor, [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        int flags, uint mask, out FileMetadata metadata);
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    [DllImport("libc", EntryPoint = "geteuid", ExactSpelling = true)]
    private static extern uint GetEffectiveUserId();
}

/// <summary>Claude's durable generation and resolved flag (spec 9.2.3). Codex keeps the same fact in CodexAuthenticationScopeStore.</summary>
internal sealed class ClaudeCodeAuthenticationJournal(NativeAuthenticationScopeFile file)
{
    internal static ClaudeCodeAuthenticationJournal For(ClaudeCodeSettings settings) => new(new(settings.HomePath, "Claude"));

    internal readonly record struct State(long Generation, bool Ready);

    internal State Load()
    {
        try
        {
            if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("Persistent Claude authentication requires the supported Linux host.");
            if (file.ReadBounded() is not { } bytes) return new(0, true);
            using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { AllowDuplicateProperties = false, MaxDepth = 2 });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || root.EnumerateObject().Count() != 3
                || !root.TryGetProperty("version", out var version) || !version.TryGetInt32(out var value) || value != 1
                || !root.TryGetProperty("generation", out var generation) || !generation.TryGetInt64(out var number) || number < 0
                || !root.TryGetProperty("ready", out var ready) || ready.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                throw new JsonException("Invalid scope metadata schema.");
            return new(number, ready.GetBoolean());
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or FormatException)
        {
            throw new ProviderUnavailableException("Claude authentication scope metadata could not be verified.", exception);
        }
    }

    // The account's transitions are rare, and the writer lease waits on this: a short blocking commit is the simple correct form.
    internal void Publish(long generation, bool ready)
    {
        try
        {
            file.PublishAsync(JsonSerializer.SerializeToUtf8Bytes(new { version = 1, generation, ready })).GetAwaiter().GetResult();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or AggregateException or PlatformNotSupportedException)
        {
            throw new ProviderUnavailableException("Claude authentication scope could not be durably committed.", exception);
        }
    }
}
