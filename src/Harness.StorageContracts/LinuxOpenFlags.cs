using System.Runtime.InteropServices;

namespace Harness.Storage;

/// <summary>
/// The Linux open(2) flags .NET does not expose, for the server and the storage-mount helper. O_DIRECTORY and O_NOFOLLOW have
/// other values on ARM, where the x86 ones mean O_DIRECT and O_LARGEFILE: opening a directory fails, and a symbolic link is
/// followed without an error. The others are the same on both.
/// </summary>
public static class LinuxOpenFlags
{
    private static readonly bool Arm = RuntimeInformation.ProcessArchitecture is Architecture.Arm64 or Architecture.Arm;

    public const int WriteOnly = 0x01;
    public const int Create = 0x40;
    public const int Exclusive = 0x80;
    public const int NonBlock = 0x800;
    public const int CloseOnExec = 0x80000;
    public const int PathOnly = 0x200000;
    public static readonly int Directory = Arm ? 0x4000 : 0x10000;
    public static readonly int NoFollow = Arm ? 0x8000 : 0x20000;
}
