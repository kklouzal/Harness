using System.Diagnostics;
using System.Runtime.InteropServices;

internal sealed record ClaudeCodeSettings(string ExecutablePath, string HomePath, string RequiredVersion)
{
    internal const string DefaultExecutablePath = "/usr/local/bin/claude";
    // The image pins this exact official native release (Dockerfile claude-code stage).
    internal const string NativeVersion = "2.1.358";
    internal const string DefaultRequiredVersion = NativeVersion + " (Claude Code)";
    /// <summary>
    /// The most Claude Code sessions subagents may fill, and the most in all, for the account's native container (1 GiB,
    /// OwnerPodTemplate). Each session is a process of its own: measured with this release, six streaming at once held 180 MiB
    /// (at most 239 MiB) beyond the program's 80 MiB, which they share. The rest is for longer transcripts, the worker and Codex.
    /// </summary>
    internal const int MaximumRequestsAtOnce = 8, MaximumSessions = 12;
    private const UnixFileMode PrivateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    internal string PrepareHome()
    {
        if (!Path.IsPathFullyQualified(HomePath)
            || !Path.IsPathFullyQualified(ExecutablePath) || RequiredVersion != DefaultRequiredVersion)
            throw new ProviderUnavailableException("Claude native runtime settings are invalid.");
        EnsurePrivateDirectory(HomePath);
        EnsurePrivateDirectory(Path.Combine(HomePath, "config"));
        EnsurePrivateDirectory(Path.Combine(HomePath, "tmp"));
        return HomePath;
    }

    // Authentication invokes the same unmodified binary with this exact owned
    // HOME/config. No subscription token or inherited Harness secret is copied.
    internal ProcessStartInfo StartInfo(IReadOnlyList<string> arguments,
        string? workingDirectory = null, Func<string, string?>? readEnvironment = null)
    {
        var home = PrepareHome();
        var start = new ProcessStartInfo(ExecutablePath)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = workingDirectory ?? home
        };
        start.Environment.Clear();
        readEnvironment ??= Environment.GetEnvironmentVariable;
        foreach (var name in new[] { "PATH", "LANG", "LC_ALL", "SSL_CERT_FILE", "SSL_CERT_DIR" })
            if (readEnvironment(name) is { Length: > 0 } value) start.Environment[name] = value;
        start.Environment["HOME"] = home;
        start.Environment["CLAUDE_CONFIG_DIR"] = Path.Combine(home, "config");
        start.Environment["CLAUDE_CODE_TMPDIR"] = Path.Combine(home, "tmp");
        start.Environment["DISABLE_AUTOUPDATER"] = "1";
        start.Environment["CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC"] = "1";
        start.Environment["CLAUDE_CODE_DISABLE_AUTO_MEMORY"] = "1";
        start.Environment["ENABLE_TOOL_SEARCH"] = "false";
        start.Environment["CLAUDE_CODE_MAX_MCP_DESCRIPTION_LENGTH"] =
            ClaudeCodeProtocol.MaxToolDescriptionLength.ToString(System.Globalization.CultureInfo.InvariantCulture);
        // The short sign-in link leaves out the state that a pasted code is checked against.
        start.Environment["CLAUDE_CODE_FULL_SIGN_IN_LINK"] = "1";
        start.Environment["TERM"] = "dumb";
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        return start;
    }

    internal static void EnsurePrivateDirectory(string path)
    {
        if (!OperatingSystem.IsLinux())
            throw new ProviderUnavailableException("The configured Claude native host requires Linux ownership validation.");
        if (!Directory.Exists(path))
        {
            Directory.CreateDirectory(path, PrivateMode);
            // A setgid parent makes the new directory 02700; a directory Harness creates is exactly 0700.
            File.SetUnixFileMode(path, PrivateMode);
        }
        // statx is Linux's fixed 256-byte UAPI, independent of libc stat layout.
        // AT_SYMLINK_NOFOLLOW prevents accepting a substituted credential dir.
        if (Statx(-100, path, 0x100, 0x1 | 0x2 | 0x8, out var metadata) != 0
            || (metadata.Mask & (0x1 | 0x2 | 0x8)) != (0x1 | 0x2 | 0x8)
            || (metadata.Mode & 0xf000) != 0x4000 || metadata.Uid != GetEffectiveUserId()
            || (metadata.Mode & 0x1ff) != 0x1c0)
            throw new ProviderUnavailableException("Claude native state must be a private directory owned by the service user.");
    }

    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct DirectoryMetadata
    {
        [FieldOffset(0)] internal uint Mask;
        [FieldOffset(20)] internal uint Uid;
        [FieldOffset(28)] internal ushort Mode;
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    [DllImport("libc", EntryPoint = "statx", SetLastError = true, CharSet = CharSet.Ansi,
        BestFitMapping = false, ThrowOnUnmappableChar = true)]
    private static extern int Statx(int directory, string path, int flags, uint mask, out DirectoryMetadata metadata);

    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    [DllImport("libc", EntryPoint = "geteuid")]
    private static extern uint GetEffectiveUserId();
}
