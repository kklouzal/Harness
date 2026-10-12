using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

internal enum CodexAuthenticationOutcome { Succeeded, Unchanged, Unresolved }
internal sealed record CodexAuthenticationAttempt(Guid Id, Guid? PreviousPending);

internal interface ICodexAuthenticationScopeStore
{
    Task<long> ReadGenerationAsync(CancellationToken cancellationToken = default);
    Task<CodexAuthenticationAttempt> BeginLoginAsync(CancellationToken cancellationToken = default);
    Task CompleteLoginAsync(CodexAuthenticationAttempt attempt, CodexAuthenticationOutcome outcome);
    Task<CodexAuthenticationUseLease> AcquireUseAsync(CancellationToken cancellationToken = default);
    Task<CodexAuthenticationInspectionLease> AcquireInspectionAsync(CancellationToken cancellationToken = default);
    Task<CodexAuthenticationInspectionLease> AcquireDiagnosticInspectionAsync(CancellationToken cancellationToken = default);
}

// The private, single-server Codex home has one Harness metadata owner. No CLI
// credential files are read or changed here. A durable pending marker precedes
// native login, so interruption between native persistence and our success
// commit cannot attach an earlier account's continuation after a restart.
internal sealed class CodexAuthenticationScopeStore(CodexSettings settings) : ICodexAuthenticationScopeStore
{
    private const int MaximumBytes = 1_024;
    private readonly string _directory = Path.Combine(Path.GetFullPath(settings.HomePath), ".harness");
    private readonly SemaphoreSlim _gate = new(1, 1);
    private State? _state;
    private Guid? _activeAttempt;
    private int _users;
    private bool _diagnosticInspection;
    private Exception? _failure;
    internal string FilePath => Path.Combine(_directory, "authentication-scope.json");

    public async Task<long> ReadGenerationAsync(CancellationToken cancellationToken = default)
    {
        await using var use = await AcquireUseAsync(cancellationToken);
        return use.Generation;
    }

    public Task<CodexAuthenticationUseLease> AcquireUseAsync(CancellationToken cancellationToken = default) =>
        AcquireAsync(cancellationToken);

    public async Task<CodexAuthenticationInspectionLease> AcquireInspectionAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (_diagnosticInspection) throw new CodexDiagnosticCapacityException();
            // Account presence remains inspectable even if our own journal is
            // corrupt or a prior credential outcome is unresolved. No invented
            // continuation generation accompanies that independent observation.
            checked { _users++; }
            var known = _failure is null && _activeAttempt is null && _state is { Pending: null } state
                ? (long?)state.Generation : null;
            return new(known, ReleaseUseAsync);
        }
        finally { _gate.Release(); }
    }

    public async Task<CodexAuthenticationInspectionLease> AcquireDiagnosticInspectionAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            // Inspection remains available without a usable continuation journal,
            // but cannot overlap accepted execution or a managed login attempt.
            if (_users != 0 || _activeAttempt is not null || _diagnosticInspection)
                throw new CodexDiagnosticCapacityException();
            _diagnosticInspection = true;
            _users = 1;
            return new(null, ReleaseDiagnosticInspectionAsync);
        }
        finally { _gate.Release(); }
    }

    private async ValueTask ReleaseDiagnosticInspectionAsync()
    {
        await _gate.WaitAsync();
        try
        {
            if (!_diagnosticInspection || _users != 1)
                throw new InvalidOperationException("Codex diagnostic inspection ownership was lost.");
            _users = 0;
            _diagnosticInspection = false;
        }
        finally { _gate.Release(); }
    }

    private async Task<CodexAuthenticationUseLease> AcquireAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (_diagnosticInspection) throw new CodexDiagnosticCapacityException();
            var state = await LoadAsync(cancellationToken);
            if (state.Pending is not null || _activeAttempt is not null)
                throw new CodexAppServerProtocolException("Codex authentication scope is unsettled; complete a new sign-in before native execution.");
            checked { _users++; }
            return new(state.Generation, ReleaseUseAsync);
        }
        finally { _gate.Release(); }
    }

    private async ValueTask ReleaseUseAsync()
    {
        await _gate.WaitAsync();
        try
        {
            if (_users <= 0) throw new InvalidOperationException("Codex authentication-use accounting underflowed.");
            _users--;
        }
        finally { _gate.Release(); }
    }

    public async Task<CodexAuthenticationAttempt> BeginLoginAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var state = await LoadAsync(cancellationToken);
            if (_users != 0 || _activeAttempt is not null) throw new CodexLoginCapacityException();
            if (state.Generation == long.MaxValue)
                throw new CodexAppServerProtocolException("Codex authentication generation is exhausted.");
            var attempt = new CodexAuthenticationAttempt(Guid.NewGuid(), state.Pending);
            _activeAttempt = attempt.Id;
            await PublishAsync(new(state.Generation, attempt.Id));
            return attempt;
        }
        finally { _gate.Release(); }
    }

    public async Task CompleteLoginAsync(CodexAuthenticationAttempt attempt, CodexAuthenticationOutcome outcome)
    {
        await _gate.WaitAsync();
        try
        {
            ThrowIfFailed();
            if (_state is null || _activeAttempt != attempt.Id || _state.Pending != attempt.Id)
                throw new InvalidOperationException("Codex authentication attempt no longer owns its scope transaction.");
            var next = outcome switch
            {
                CodexAuthenticationOutcome.Succeeded => new State(checked(_state.Generation + 1), null),
                CodexAuthenticationOutcome.Unchanged => new State(_state.Generation, attempt.PreviousPending),
                CodexAuthenticationOutcome.Unresolved => _state,
                _ => throw new ArgumentOutOfRangeException(nameof(outcome))
            };
            if (outcome != CodexAuthenticationOutcome.Unresolved) await PublishAsync(next);
            _activeAttempt = null;
        }
        finally { _gate.Release(); }
    }

    private async Task<State> LoadAsync(CancellationToken cancellationToken)
    {
        ThrowIfFailed();
        if (_state is not null) return _state;
        try
        {
            if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("Persistent Codex authentication requires the supported Linux server.");
            await using var stream = OpenMetadataRead();
            if (stream.Length > MaximumBytes) throw new JsonException("Scope metadata exceeds its bound.");
            var bytes = new byte[MaximumBytes + 1];
            var length = 0;
            while (length < bytes.Length)
            {
                var read = await stream.ReadAsync(bytes.AsMemory(length), cancellationToken);
                if (read == 0) break;
                length += read;
            }
            if (length > MaximumBytes) throw new JsonException("Scope metadata exceeds its bound.");
            using var document = JsonDocument.Parse(bytes.AsMemory(0, length), new JsonDocumentOptions
            {
                AllowDuplicateProperties = false,
                MaxDepth = 2
            });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || root.EnumerateObject().Count() != 3
                || !root.TryGetProperty("version", out var version) || version.ValueKind != JsonValueKind.Number
                || !version.TryGetInt32(out var value) || value != 1
                || !root.TryGetProperty("generation", out var generation) || generation.ValueKind != JsonValueKind.Number
                || !generation.TryGetInt64(out var number) || number < 0
                || !root.TryGetProperty("pending", out var pending))
                throw new JsonException("Invalid scope metadata schema.");
            Guid? pendingId = null;
            if (pending.ValueKind != JsonValueKind.Null)
            {
                if (!ConfigurationJson.TryReadString(pending, out var pendingText)
                    || !Guid.TryParseExact(pendingText, "D", out var id)
                    || !string.Equals(pendingText, id.ToString("D"), StringComparison.Ordinal))
                    throw new JsonException("Invalid pending scope identity.");
                pendingId = id;
            }
            return _state = new(number, pendingId);
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        { return _state = new(0, null); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            _failure = exception;
            throw new CodexAppServerProtocolException("Codex authentication scope metadata could not be verified.", exception);
        }
    }

    private async Task PublishAsync(State next)
    {
        string? temporary = null;
        try
        {
            CheckLinks();
            if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("Persistent Codex authentication requires the supported Linux server.");
            if (!Directory.Exists(settings.HomePath)) throw new IOException("The preexisting private Codex home is unavailable.");
            Directory.CreateDirectory(_directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            if (File.GetUnixFileMode(_directory) != (UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute))
                throw new IOException("Codex authentication scope directory must have mode 0700.");
            // Also persist creation of the metadata directory in the preexisting
            // private Codex home before any native credential write is admitted.
            SyncDirectory(Path.GetDirectoryName(_directory)!);
            temporary = Path.Combine(_directory, $".authentication-scope.{Guid.NewGuid():N}.tmp");
            var bytes = JsonSerializer.SerializeToUtf8Bytes(new
            { version = 1, generation = next.Generation, pending = next.Pending?.ToString("D") });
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
            SyncDirectory(_directory);
            _state = next;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _failure = exception;
            throw new CodexAppServerProtocolException("Codex authentication scope could not be durably committed.", exception);
        }
        finally
        {
            if (temporary is not null)
            {
                try { File.Delete(temporary); }
                catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException)
                {
                    var combined = _failure is null ? cleanup : new AggregateException(_failure, cleanup);
                    _failure = combined;
                    throw new CodexAppServerProtocolException("Codex authentication scope temporary-file cleanup failed.", combined);
                }
            }
        }
    }

    private void CheckLinks()
    {
        if (new DirectoryInfo(_directory).LinkTarget is not null || new FileInfo(FilePath).LinkTarget is not null)
            throw new IOException("Codex authentication scope metadata must not use symbolic links.");
    }

    private FileStream OpenMetadataRead()
    {
        const int directoryFlags = 0x10000 | 0x80000 | 0x20000 | 0x800;
        using var home = OpenPinnedDirectory(settings.HomePath, directoryFlags);
        var directoryDescriptor = OpenAt(home, ".harness", directoryFlags);
        if (directoryDescriptor < 0)
        {
            var error = Marshal.GetLastPInvokeError();
            if (error == 2) throw new DirectoryNotFoundException("Codex scope directory does not exist.");
            throw new IOException("Codex scope directory could not be safely opened.", new Win32Exception(error));
        }
        using var directory = new SafeFileHandle((IntPtr)directoryDescriptor, ownsHandle: true);
        RequireTypeOwnerMode(directory, 0x4000, 0x1c0);
        var fileDescriptor = OpenAt(directory, "authentication-scope.json", 0x80000 | 0x20000 | 0x800);
        if (fileDescriptor < 0)
        {
            var error = Marshal.GetLastPInvokeError();
            if (error == 2) throw new FileNotFoundException("Codex scope file does not exist.");
            throw new IOException("Codex scope file could not be safely opened.", new Win32Exception(error));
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

    private static SafeFileHandle OpenPinnedDirectory(string path, int flags)
    {
        var descriptor = OpenDirectory(path, flags);
        if (descriptor < 0)
        {
            var error = Marshal.GetLastPInvokeError();
            if (error == 2) throw new DirectoryNotFoundException("Codex home does not exist.");
            throw new IOException("Codex home could not be safely opened.", new Win32Exception(error));
        }
        var handle = new SafeFileHandle((IntPtr)descriptor, ownsHandle: true);
        try { RequireTypeOwnerMode(handle, 0x4000, 0x1c0); return handle; }
        catch { handle.Dispose(); throw; }
    }

    private static void RequireTypeOwnerMode(SafeFileHandle handle, ushort type, ushort permissions)
    {
        const uint fields = 0x0001 | 0x0002 | 0x0008;
        if (Statx(handle, "", 0x1000, fields, out var metadata) != 0)
            throw new IOException("Codex metadata object could not be verified.", new Win32Exception(Marshal.GetLastPInvokeError()));
        if ((metadata.Mask & fields) != fields || (metadata.Mode & 0xf000) != type
            || (metadata.Mode & 0x0fff) != permissions || metadata.Uid != GetEffectiveUserId())
            throw new IOException("Codex metadata requires the owned private directory and regular file.");
    }

    private void ThrowIfFailed()
    {
        if (_failure is not null)
            throw new CodexAppServerProtocolException("Codex authentication scope persistence is unavailable.", _failure);
    }

    // Linux open flags are from the pinned target's fcntl ABI: directory-only,
    // close-on-exec, no symlink following. No descriptor crosses this boundary.
    private static void SyncDirectory(string path)
    {
        var descriptor = OpenDirectory(path, 0x10000 | 0x80000 | 0x20000);
        if (descriptor < 0) throw new IOException("Codex metadata directory could not be opened for durability.", new Win32Exception(Marshal.GetLastPInvokeError()));
        Exception? failure = null;
        try
        {
            if (Fsync(descriptor) != 0)
                failure = new IOException("Codex metadata directory sync failed.", new Win32Exception(Marshal.GetLastPInvokeError()));
        }
        finally
        {
            if (Close(descriptor) != 0)
            {
                var cleanup = new IOException("Codex metadata directory close failed.", new Win32Exception(Marshal.GetLastPInvokeError()));
                failure = failure is null ? cleanup : new AggregateException(failure, cleanup);
            }
        }
        if (failure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    [DllImport("libc", EntryPoint = "open", SetLastError = true, CharSet = CharSet.Ansi, ExactSpelling = true)]
    private static extern int OpenDirectory([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    [DllImport("libc", EntryPoint = "fsync", SetLastError = true, ExactSpelling = true)]
    private static extern int Fsync(int descriptor);
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    [DllImport("libc", EntryPoint = "close", SetLastError = true, ExactSpelling = true)]
    private static extern int Close(int descriptor);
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

    private sealed record State(long Generation, Guid? Pending);
}

internal sealed class CodexAuthenticationUseLease(long generation, Func<ValueTask> release) : IAsyncDisposable
{
    private int _released;
    internal long Generation { get; } = generation;
    public ValueTask DisposeAsync() => Interlocked.Exchange(ref _released, 1) == 0 ? release() : ValueTask.CompletedTask;
}

internal sealed class CodexAuthenticationInspectionLease(long? knownGeneration, Func<ValueTask> release) : IAsyncDisposable
{
    private int _released;
    internal long? KnownGeneration { get; } = knownGeneration;
    public ValueTask DisposeAsync() => Interlocked.Exchange(ref _released, 1) == 0 ? release() : ValueTask.CompletedTask;
}
