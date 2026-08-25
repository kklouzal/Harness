using System.Diagnostics;

internal sealed record CodexAppServerLaunchOptions(
    string FileName,
    IReadOnlyList<string> Arguments,
    string? WorkingDirectory = null,
    IReadOnlyDictionary<string, string?>? Environment = null)
{
    internal static CodexAppServerLaunchOptions Default { get; } =
        new("codex", ["app-server", "--stdio"]);
}

internal interface ICodexAppServerProcessFactory
{
    ICodexAppServerProcess Start(CodexAppServerLaunchOptions options);
}

internal interface ICodexAppServerProcess : IAsyncDisposable
{
    Stream StandardInput { get; }
    Stream StandardOutput { get; }
    Stream StandardError { get; }
    bool HasExited { get; }
    int? ExitCode { get; }
    Task WaitForExitAsync(CancellationToken cancellationToken);
    void Kill();
}

internal sealed class CodexAppServerProcessFactory : ICodexAppServerProcessFactory
{
    private static readonly string[] InheritedEnvironmentAllowlist =
    [
        "PATH",
        "HOME",
        "CODEX_HOME",
        "XDG_CONFIG_HOME",
        "XDG_CACHE_HOME",
        "XDG_DATA_HOME",
        "XDG_RUNTIME_DIR",
        "TMPDIR",
        "LANG",
        "LC_ALL",
        "SSL_CERT_FILE",
        "SSL_CERT_DIR"
    ];

    public ICodexAppServerProcess Start(CodexAppServerLaunchOptions options)
    {
        var startInfo = BuildStartInfo(options);
        var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
        try
        {
            if (!process.Start())
                throw new InvalidOperationException("Codex app-server process could not be started.");
            return new SystemCodexAppServerProcess(process);
        }
        catch
        {
            process.Dispose();
            throw;
        }
    }

    internal static ProcessStartInfo BuildStartInfo(
        CodexAppServerLaunchOptions options,
        Func<string, string?>? readEnvironment = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.FileName);
        readEnvironment ??= Environment.GetEnvironmentVariable;

        var startInfo = new ProcessStartInfo
        {
            FileName = options.FileName,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        if (!string.IsNullOrWhiteSpace(options.WorkingDirectory))
            startInfo.WorkingDirectory = options.WorkingDirectory;
        foreach (var argument in options.Arguments)
            startInfo.ArgumentList.Add(argument);

        // Match ExecTool's deterministic child-process posture: do not leak the Harness
        // environment, then reconstruct only Codex's executable/config/runtime dependencies.
        startInfo.Environment.Clear();
        foreach (var name in InheritedEnvironmentAllowlist)
        {
            var value = readEnvironment(name);
            if (!string.IsNullOrEmpty(value)) startInfo.Environment[name] = value;
        }

        // Explicit launch options are authoritative and can add, replace, or remove values.
        if (options.Environment is not null)
        {
            foreach (var (name, value) in options.Environment)
            {
                ArgumentException.ThrowIfNullOrWhiteSpace(name);
                if (value is null) startInfo.Environment.Remove(name);
                else startInfo.Environment[name] = value;
            }
        }

        return startInfo;
    }

    private sealed class SystemCodexAppServerProcess(Process process) : ICodexAppServerProcess
    {
        public Stream StandardInput => process.StandardInput.BaseStream;
        public Stream StandardOutput => process.StandardOutput.BaseStream;
        public Stream StandardError => process.StandardError.BaseStream;
        public bool HasExited => process.HasExited;
        public int? ExitCode => process.HasExited ? process.ExitCode : null;
        public Task WaitForExitAsync(CancellationToken cancellationToken) =>
            process.WaitForExitAsync(cancellationToken);
        public void Kill()
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
        public ValueTask DisposeAsync()
        {
            process.Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
