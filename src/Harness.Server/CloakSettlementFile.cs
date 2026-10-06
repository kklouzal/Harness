using System.Diagnostics;
using System.Runtime.InteropServices;

// Project-owned two-byte supervisor protocol: retained inode state0/R/S,
// separate cancellation0/C. Exit code/EOF/path replacement never supplies proof.
internal sealed class CloakSettlementFile : IDisposable
{
    private FileStream? _file;
    private readonly object _cleanupGate = new();
    private volatile bool _settled;
    internal string Path { get; }

    internal CloakSettlementFile(string accountDirectory)
    {
        Path = System.IO.Path.Combine(accountDirectory, $"{Guid.NewGuid():N}.settlement");
    }

    internal void Initialize()
    {
        if (!OperatingSystem.IsLinux()) throw new ChannelAuthenticationUnavailableException("Cloak supervisor proof requires Linux.");
        if (_file is not null) throw new InvalidOperationException("Cloak proof inode is already initialized.");
        _file = new(Path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.ReadWrite,
            4096, FileOptions.Asynchronous);
        File.SetUnixFileMode(_file.SafeFileHandle, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        _file.Write("00"u8);
        _file.Flush();
    }

    internal async Task WaitReadyAsync(Process process, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(3));
        while (true)
        {
            var state = await ReadStateAsync(deadline.Token);
            if (state == 'R') return;
            if (state == 'S' || process.HasExited)
                throw new ChannelAuthenticationUnavailableException("Cloak supervisor exited before credential dispatch.");
            await Task.Delay(25, deadline.Token);
        }
    }

    internal async Task ConfirmSettlementAsync(Process process)
    {
        if (_settled) return;
        var file = _file ?? throw new ChannelAuthenticationUnavailableException("Cloak retained settlement inode is unavailable.");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await RandomAccess.WriteAsync(file.SafeFileHandle, "C"u8.ToArray(), 1, deadline.Token);
        while (true)
        {
            if (await ReadStateAsync(deadline.Token) == 'S')
            {
                await process.WaitForExitAsync(deadline.Token);
                _settled = true;
                return;
            }
            if (process.HasExited)
                throw new ChannelAuthenticationUnavailableException("Cloak supervisor exited without settlement proof; ownership remains held. Restarting its server container is required to resolve lost supervision.");
            await Task.Delay(25, deadline.Token);
        }
    }

    private async Task<char> ReadStateAsync(CancellationToken cancellationToken)
    {
        var file = _file ?? throw new ChannelAuthenticationUnavailableException("Cloak retained settlement inode is unavailable.");
        var bytes = new byte[3];
        var count = await RandomAccess.ReadAsync(file.SafeFileHandle, bytes, 0, cancellationToken);
        if (count != 2 || file.Length != 2 || bytes[0] is not ((byte)'0' or (byte)'R' or (byte)'S')
            || bytes[1] is not ((byte)'0' or (byte)'C'))
            throw new ChannelAuthenticationUnavailableException("Cloak supervisor proof is malformed; settlement is unconfirmed.");
        return (char)bytes[0];
    }

    internal bool SettlementConfirmed => _settled;
    public void Dispose()
    {
        lock (_cleanupGate)
        {
            if (_file is null) return;
            // Keep the inode pinned until owned-name unlink succeeds. A renamed
            // or replaced path is not authority to delete the replacement.
            if (Statx(_file.SafeFileHandle.DangerousGetHandle().ToInt32(), "", 0x1000, 0x101, out var held) != 0)
                throw new ChannelAuthenticationUnavailableException("Cloak retained proof inode could not be inspected; artifact cleanup remains held.");
            if (Statx(-100, Path, 0x100, 0x101, out var named) != 0)
            {
                if (Marshal.GetLastPInvokeError() != 2)
                    throw new ChannelAuthenticationUnavailableException("Cloak proof artifact could not be inspected; cleanup remains held.");
            }
            else
            {
                if ((held.Mask & 0x101) != 0x101 || (named.Mask & 0x101) != 0x101
                    || held.Inode != named.Inode || held.DeviceMajor != named.DeviceMajor
                    || held.DeviceMinor != named.DeviceMinor || (named.Mode & 0xf000) != 0x8000)
                    throw new ChannelAuthenticationUnavailableException("Cloak proof artifact name no longer identifies its retained inode; replacement was not deleted.");
                // The private GUID name has one project owner; untrusted Node
                // code/hostile same-UID filesystem mutation is not this boundary.
                File.Delete(Path);
            }
            _file.Dispose();
            _file = null;
        }
    }

    // Linux uapi statx is a fixed256-byte, explicitly versioned binary layout;
    // supervisor.c static assertions independently check these consumed fields.
    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct Metadata
    {
        [FieldOffset(0)] internal uint Mask;
        [FieldOffset(28)] internal ushort Mode;
        [FieldOffset(32)] internal ulong Inode;
        [FieldOffset(136)] internal uint DeviceMajor;
        [FieldOffset(140)] internal uint DeviceMinor;
    }
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    [DllImport("libc", EntryPoint = "statx", SetLastError = true)]
    private static extern int Statx(int descriptor, [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        int flags, uint mask, out Metadata metadata);
}
