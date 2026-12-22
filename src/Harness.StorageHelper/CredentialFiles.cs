using System.Text;
using Harness.Storage;

namespace Harness.StorageHelper;

/// <summary>
/// SMB passwords reach <c>mount.cifs</c> only through a <c>credentials=</c> file: never argv,
/// environment or the option string (where a comma would split it). Each file is created
/// exclusively with mode 0600 in a private root-owned 0700 tmpfs directory, lives only for one
/// mount attempt, and is removed afterwards whatever the outcome; a removal failure is reported,
/// never ignored. The directory outlives the container, so a file that a killed helper left is removed
/// at the next start.
/// </summary>
internal sealed class CredentialFiles
{
    private const UnixFileMode PrivateDirectoryMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    private const UnixFileMode PrivateFileMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private const string Extension = ".credentials";

    internal CredentialFiles(string directory, bool requireRootOwnedTmpfs)
    {
        if (!Path.IsPathFullyQualified(directory))
            throw new InvalidOperationException("The credential directory must be an absolute path.");
        Directory = Path.TrimEndingDirectorySeparator(directory);
        if (Native.TryGetMetadata(Directory) is not { IsDirectory: true } metadata)
            throw new InvalidOperationException($"Credential directory {Directory} must be an existing directory (not a symbolic link).");
        if (metadata.Permissions != 0x1c0)
            File.SetUnixFileMode(Directory, PrivateDirectoryMode);
        if (requireRootOwnedTmpfs && (metadata.UserId != 0 || Native.FileSystemType(Directory) != Native.TmpfsMagic))
            throw new InvalidOperationException($"Credential directory {Directory} must be a root-owned memory-backed (tmpfs) directory.");
        if (Native.TryGetMetadata(Directory) is not { Permissions: 0x1c0 })
            throw new InvalidOperationException($"Credential directory {Directory} must have mode 0700.");
        foreach (var left in System.IO.Directory.EnumerateFiles(Directory, "*" + Extension)) Remove(left);
    }

    internal string Directory { get; }

    internal static string Format(SmbCredential credential)
    {
        var text = new StringBuilder();
        text.Append("username=").Append(credential.Username).Append('\n');
        text.Append("password=").Append(credential.Password).Append('\n');
        if (credential.Domain is { } domain) text.Append("domain=").Append(domain).Append('\n');
        return text.ToString();
    }

    /// <summary>
    /// Writes a fresh credential file and returns its path. The credential is the one
    /// <see cref="RemoteStorageValidation.Validate"/> returned (no line breaks or NUL can add lines).
    /// </summary>
    internal string Write(SmbCredential credential)
    {
        var path = Path.Combine(Directory, $"{Guid.NewGuid():N}{Extension}");
        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            Share = FileShare.None,
            UnixCreateMode = PrivateFileMode
        };
        try
        {
            using var stream = new FileStream(path, options);
            stream.Write(Encoding.UTF8.GetBytes(Format(credential)));
        }
        catch
        {
            if (File.Exists(path)) File.Delete(path);
            throw;
        }
        return path;
    }

    internal static void Remove(string path)
    {
        File.Delete(path);
        if (File.Exists(path)) throw new IOException($"Credential file {path} still exists after removal.");
    }
}
