using System.Diagnostics;
using System.Text;

internal sealed record CodexSettings(string ExecutablePath, string HomePath, string RequiredVersion)
{
    internal const string DefaultExecutablePath = "/usr/local/bin/codex";
    internal const string DefaultHomePath = "/var/lib/harness/codex";
    internal const string DefaultRequiredVersion = "codex-cli 0.149.0";

    internal static CodexSettings FromConfiguration(IConfiguration configuration) =>
        new(
            configuration["Codex:ExecutablePath"] ?? DefaultExecutablePath,
            configuration["Codex:HomePath"] ?? DefaultHomePath,
            configuration["Codex:RequiredVersion"] ?? DefaultRequiredVersion);

    internal CodexAppServerLaunchOptions LaunchOptions(string? workingDirectory = null) =>
        new(ExecutablePath, ["app-server", "--stdio"], workingDirectory,
            new Dictionary<string, string?> { ["CODEX_HOME"] = HomePath });
}

internal interface ICodexStartupAdmission
{
    Task AdmitAsync(CancellationToken cancellationToken = default);
}

internal interface ICodexVersionProbe
{
    Task<CodexVersionProbeResult> ProbeAsync(string executablePath, CancellationToken cancellationToken, string argument = "--version");
}

internal sealed record CodexVersionProbeResult(int ExitCode, string StandardOutput, string StandardError);

internal sealed class CodexVersionProbe : ICodexVersionProbe
{
    private const int MaxOutputBytes = 4_096;
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(10);

    public async Task<CodexVersionProbeResult> ProbeAsync(
        string executablePath,
        CancellationToken cancellationToken,
        string argument = "--version")
    {
        cancellationToken.ThrowIfCancellationRequested();
        var startInfo = new ProcessStartInfo
        {
            FileName = executablePath,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        startInfo.ArgumentList.Add(argument);
        startInfo.Environment.Clear();
        startInfo.Environment["PATH"] = "/usr/local/bin:/usr/bin:/bin";

        using var process = new Process { StartInfo = startInfo };
        try
        {
            if (!process.Start())
                throw new InvalidOperationException("Codex executable could not be started.");
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            throw new CodexStartupAdmissionException("Codex executable is missing or cannot be started.", exception);
        }

        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        lifetime.CancelAfter(ProbeTimeout);
        var stdoutTask = ReadBoundedAsync(process.StandardOutput, lifetime.Token);
        var stderrTask = ReadBoundedAsync(process.StandardError, lifetime.Token);
        var exitTask = process.WaitForExitAsync(lifetime.Token);
        Task[] tasks = [stdoutTask, stderrTask, exitTask];
        try
        {
            // Observe either pipe failure immediately, before a writer can block on
            // the pipe that is no longer being drained.
            var pending = tasks.ToList();
            while (pending.Count != 0)
            {
                var completed = await Task.WhenAny(pending);
                await completed;
                pending.Remove(completed);
            }
            return new(process.ExitCode, await stdoutTask, await stderrTask);
        }
        catch (Exception failure)
        {
            await lifetime.CancelAsync();
            try
            {
                try
                {
                    if (!process.HasExited) process.Kill(entireProcessTree: true);
                }
                catch (InvalidOperationException) when (process.HasExited) { }
                await process.WaitForExitAsync(CancellationToken.None);
            }
            catch (Exception cleanupFailure)
            {
                throw new AggregateException("Codex version probe failed and its process could not be stopped.",
                    failure, cleanupFailure);
            }
            finally
            {
                try { await Task.WhenAll(tasks); }
                catch { /* All reader/exit failures are observed; preserve the original failure. */ }
            }
            if (failure is OperationCanceledException && !cancellationToken.IsCancellationRequested)
                throw new CodexStartupAdmissionException("Codex version probe exceeded its 10-second timeout.", failure);
            throw;
        }
    }

    private static async Task<string> ReadBoundedAsync(StreamReader reader, CancellationToken cancellationToken)
    {
        var value = new StringBuilder(MaxOutputBytes);
        var buffer = new char[1_024];
        var byteCount = 0;
        while (true)
        {
            var length = await reader.ReadAsync(buffer.AsMemory(), cancellationToken);
            if (length == 0) return value.ToString();
            byteCount += Encoding.UTF8.GetByteCount(buffer.AsSpan(0, length));
            if (byteCount > MaxOutputBytes)
                throw new CodexStartupAdmissionException("Codex version output exceeded its configured limit.");
            value.Append(buffer, 0, length);
        }
    }
}

internal sealed class CodexStartupAdmission(
    CodexSettings settings,
    ICodexVersionProbe versionProbe,
    IConfiguration configuration) : ICodexStartupAdmission
{
    public async Task AdmitAsync(CancellationToken cancellationToken = default)
    {
        ValidateSettings();
        var configuredEnvironmentHome = configuration["CODEX_HOME"]
            ?? Environment.GetEnvironmentVariable("CODEX_HOME");
        if (!string.Equals(configuredEnvironmentHome, settings.HomePath, StringComparison.Ordinal))
            throw new CodexStartupAdmissionException(
                $"Effective CODEX_HOME must exactly match the configured Codex home '{settings.HomePath}'.");

        var result = await versionProbe.ProbeAsync(settings.ExecutablePath, cancellationToken);
        if (result.ExitCode != 0
            || !string.Equals(result.StandardOutput.TrimEnd('\r', '\n'), settings.RequiredVersion, StringComparison.Ordinal))
            throw new CodexStartupAdmissionException(
                $"Codex executable must report exact version '{settings.RequiredVersion}'.");

        // The pinned bare-binary layout resolves this sibling, not PATH. The helper
        // has no version command; release and binary hashes are verified in the image.
        var executable = new FileInfo(settings.ExecutablePath);
        var resolved = executable.LinkTarget is null ? executable.FullName
            : executable.ResolveLinkTarget(returnFinalTarget: true)!.FullName;
        var hostPath = Path.Combine(Path.GetDirectoryName(resolved)!, "codex-code-mode-host");
        CodexVersionProbeResult host;
        try
        {
            host = await versionProbe.ProbeAsync(hostPath, cancellationToken, "--help");
        }
        catch (CodexStartupAdmissionException exception)
        {
            throw new CodexStartupAdmissionException("Codex code-mode host is missing or cannot be started.", exception);
        }
        if (host.ExitCode != 0
            || !host.StandardOutput.StartsWith("Usage: codex-code-mode-host ", StringComparison.Ordinal))
            throw new CodexStartupAdmissionException("Codex code-mode host is missing or cannot be started.");

        if (!Directory.Exists(settings.HomePath))
            throw new CodexStartupAdmissionException("Configured Codex home does not exist.");
    }

    private void ValidateSettings()
    {
        if (!Path.IsPathFullyQualified(settings.ExecutablePath)
            || !Path.IsPathFullyQualified(settings.HomePath)
            || string.IsNullOrWhiteSpace(settings.RequiredVersion))
            throw new CodexStartupAdmissionException("Codex startup settings are invalid.");

        EnsurePrivateHomeDirectory(settings.HomePath);
    }

    private static void EnsurePrivateHomeDirectory(string homePath)
    {
        if (!OperatingSystem.IsLinux()) return;
        try
        {
            var mode = File.GetUnixFileMode(homePath);
            const UnixFileMode privateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
            if ((mode & (UnixFileMode.GroupRead
                         | UnixFileMode.GroupWrite
                         | UnixFileMode.GroupExecute
                         | UnixFileMode.OtherRead
                         | UnixFileMode.OtherWrite
                         | UnixFileMode.OtherExecute)) != 0
                || (mode & privateMode) != privateMode)
                throw new CodexStartupAdmissionException(
                    "Configured Codex home must have Unix mode 0700.");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new CodexStartupAdmissionException(
                "Configured Codex home permissions could not be verified.", exception);
        }
    }
}

internal sealed class CodexStartupAdmissionException(string message, Exception? innerException = null)
    : ProviderUnavailableException(message, innerException);
