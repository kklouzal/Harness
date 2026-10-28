using System.Diagnostics;
using System.Text;

internal sealed record CodexSettings(string ExecutablePath, string HomePath, string RequiredVersion)
{
    internal const string DefaultExecutablePath = "/usr/local/bin/codex";
    internal const string DefaultHomePath = "/var/lib/harness/codex";
    internal const string DefaultRequiredVersion = "codex-cli 0.164.0";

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

internal sealed class CodexVersionProbe : ICodexVersionProbe, IAsyncDisposable
{
    private const int MaxOutputBytes = 4_096;
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan CleanupTimeout = TimeSpan.FromSeconds(5);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private ProbeOperation? _owned;
    private bool _disposed;

    public CodexVersionProbe() { }

    public Task<CodexVersionProbeResult> ProbeAsync(
        string executablePath,
        CancellationToken cancellationToken,
        string argument = "--version")
    {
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
        return ProbePreparedAsync(startInfo, cancellationToken);
    }

    internal async Task<CodexVersionProbeResult> ProbePreparedAsync(
        ProcessStartInfo startInfo, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await _gate.WaitAsync(cancellationToken);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_owned is { } held)
            {
                var recovered = await held.StopAsync();
                if (recovered.Settled) _owned = null;
                ThrowCleanupFailure(null, recovered);
            }
            var process = new Process { StartInfo = startInfo };
            var operation = new ProbeOperation(process);
            _owned = operation;
            try
            {
                operation.Start(cancellationToken);
                // Observe either pipe failure immediately, before a writer can block on
                // the pipe that is no longer being drained.
                var pending = operation.Tasks.ToList();
                while (pending.Count != 0)
                {
                    var completed = await Task.WhenAny(pending);
                    await completed;
                    pending.Remove(completed);
                }
                var result = new CodexVersionProbeResult(process.ExitCode,
                    await operation.StandardOutput, await operation.StandardError);
                await operation.ReleaseAsync();
                _owned = null;
                return result;
            }
            catch (Exception failure)
            {
                operation.Failure = failure is OperationCanceledException && !cancellationToken.IsCancellationRequested
                    ? new CodexStartupAdmissionException("Codex version probe exceeded its 10-second timeout.", failure)
                    : failure;
                var cleanup = await operation.StopAsync();
                if (cleanup.Settled) _owned = null;
                ThrowCleanupFailure(operation.Failure, cleanup);
                throw; // The primary operation always fails, even after confirmed cleanup.
            }
        }
        finally { _gate.Release(); }
    }

    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync();
        try
        {
            _disposed = true;
            if (_owned is not { } operation) return;
            var cleanup = await operation.StopAsync();
            if (cleanup.Settled) _owned = null;
            // A previous operation failure was already returned. Disposal still
            // reports real cleanup faults and unconfirmed retained ownership.
            ThrowCleanupFailure(null, cleanup);
        }
        finally { _gate.Release(); }
    }

    private static void ThrowCleanupFailure(Exception? primary, CleanupResult result)
    {
        var failures = new List<Exception>();
        if (primary is not null) failures.Add(primary);
        foreach (var failure in result.Failures)
        {
            IEnumerable<Exception> actual = failure is AggregateException aggregate
                ? aggregate.Flatten().InnerExceptions : [failure];
            foreach (var item in actual)
                if (!failures.Any(existing => ReferenceEquals(existing, item))) failures.Add(item);
        }
        if (!result.Settled)
            throw new CodexStartupAdmissionException(
                "Codex version probe cleanup remains unconfirmed; its process and tasks are retained and no new probe may start.",
                failures.Count == 1 ? failures[0] : new AggregateException(failures));
        if (failures.Count == 1)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failures[0]).Throw();
        if (failures.Count > 1)
            throw new AggregateException("Codex version probe and cleanup failed; all settled work was observed.", failures);
    }

    private sealed record CleanupResult(bool Settled, IReadOnlyList<Exception> Failures);

    // One admission owner retains the process, readers, exit waiter, lifetime
    // and cancellation join together. A timeout is never disposal/proof.
    private sealed class ProbeOperation
    {
        private readonly Process _process;
        private readonly CancellationTokenSource _lifetime;
        private readonly object _cancellationGate = new();
        private CancellationTokenRegistration _parent;
        private ITimer? _timer;
        private TaskCompletionSource? _cancellation;
        private Task? _cancellationObserver;
        private Task? _controlRetirement;
        private Task? _settlement;
        private Exception? _killFailure;
        private bool _released;
        private bool _attempted;
        private bool _associated;
        private Task<string>? _stdout;
        private Task<string>? _stderr;
        private StreamReader? _stdoutReader;
        private StreamReader? _stderrReader;
        private StreamWriter? _stdinWriter;

        internal ProbeOperation(Process process)
        {
            _process = process;
            _lifetime = new CancellationTokenSource();
        }

        internal void Start(CancellationToken caller)
        {
            caller.ThrowIfCancellationRequested();
            try
            {
                _attempted = true;
                NativeProcessSignals.Stamp(_process.StartInfo);
                if (!_process.Start()) throw new InvalidOperationException("Codex executable could not be started.");
                TryAssociate();
                if (!_associated) throw new InvalidOperationException("Codex startup has no qualified process association.");
            }
            catch (Exception primary)
            {
                TryAssociate();
                if (_associated)
                {
                    try { InstallConsumers(); }
                    catch (Exception cleanup) { primary = new AggregateException(primary, cleanup); }
                }
                throw new CodexStartupAdmissionException("Codex executable startup failed; attempted ownership is retained until settled.", primary);
            }
            InstallConsumers();
            _parent = caller.UnsafeRegister(static state => ((ProbeOperation)state!).RequestCancellation(), this);
            _timer = TimeProvider.System.CreateTimer(static state => ((ProbeOperation)state!).RequestCancellation(),
                this, ProbeTimeout, Timeout.InfiniteTimeSpan);
        }

        private void TryAssociate()
        {
            try { _ = _process.Id; _associated = true; }
            catch (InvalidOperationException failure) when (failure is not ObjectDisposedException) { }
        }

        private void InstallConsumers()
        {
            var tasks = new List<Task>(3);
            var failures = new List<Exception>();
            try { _stdoutReader = _process.StandardOutput; _stdout = ReadBoundedAsync(_stdoutReader, _lifetime.Token); tasks.Add(_stdout); }
            catch (Exception failure) { failures.Add(failure); }
            try { _stderrReader = _process.StandardError; _stderr = ReadBoundedAsync(_stderrReader, _lifetime.Token); tasks.Add(_stderr); }
            catch (Exception failure) { failures.Add(failure); }
            if (_process.StartInfo.RedirectStandardInput)
            {
                try { _stdinWriter = _process.StandardInput; }
                catch (Exception failure) { failures.Add(failure); }
            }
            try { tasks.Add(_process.WaitForExitAsync(_lifetime.Token)); }
            catch (Exception failure) { failures.Add(failure); }
            Tasks = tasks.ToArray();
            if (failures.Count != 0) throw new AggregateException(failures);
        }

        internal Task<string> StandardOutput => _stdout ?? throw new InvalidOperationException("Codex stdout consumer was not initialized.");
        internal Task<string> StandardError => _stderr ?? throw new InvalidOperationException("Codex stderr consumer was not initialized.");
        internal Task[] Tasks { get; private set; } = [];
        internal Exception? Failure { get; set; }

        internal async Task<CleanupResult> StopAsync()
        {
            var failures = new List<Exception>();
            using var deadline = new CancellationTokenSource(CleanupTimeout);
            // Kill is attempted independently BEFORE invoking fallible arbitrary
            // cancellation callbacks. Cancellation cannot skip physical stop.
            if (_attempted && !_associated) TryAssociate();
            if (_associated)
            {
                try { if (!_process.HasExited) _ = NativeProcessSignals.KillTree(_process); }
                catch (InvalidOperationException) when (_process.HasExited) { }
                catch (Exception failure) { _killFailure ??= failure; }
            }
            if (_killFailure is not null) failures.Add(_killFailure);
            RequestCancellation();
            _settlement ??= SettleAfterControlRetirementAsync();
            var observedSettlement = false;
            try { await _settlement.WaitAsync(deadline.Token); }
            catch (OperationCanceledException failure) when (deadline.IsCancellationRequested
                && failure.CancellationToken == deadline.Token)
            { }
            catch (Exception failure) { observedSettlement = true; failures.Add(failure); }
            if (_associated && !_process.HasExited)
            {
                // This waiter is itself bounded and awaited; cancellation of
                // it is not physical exit proof. The process owner is retained.
                try { await _process.WaitForExitAsync(deadline.Token); }
                catch (OperationCanceledException) when (deadline.IsCancellationRequested) { }
                catch (Exception failure) { failures.Add(failure); }
            }
            if (_settlement.IsCompleted && !observedSettlement)
            {
                // Completion can race the cleanup deadline. Observe its actual
                // failure rather than infer success from the completed flag.
                try { await _settlement; }
                catch (Exception failure) { failures.Add(failure); }
            }
            var settled = (!_attempted || _associated && _process.HasExited) && _settlement.IsCompleted
                && _controlRetirement is { IsCompletedSuccessfully: true }
                && Tasks.All(task => task.IsCompleted);
            if (settled)
            {
                try { ReleaseResources(); }
                catch (Exception failure) { failures.Add(failure); settled = false; }
            }
            return new(settled, failures);
        }

        private async Task ObserveOwnShutdownAsync(Task task)
        {
            try { await task; }
            catch (OperationCanceledException failure) when (task.IsCanceled
                && _lifetime.IsCancellationRequested && failure.CancellationToken == _lifetime.Token)
            {
                // These are the three known readers/exit tasks canceled by this
                // owner's shutdown. Observe them, but never infer physical proof.
            }
        }

        private void RequestCancellation()
        {
            TaskCompletionSource completion;
            lock (_cancellationGate)
            {
                if (_cancellation is not null) return;
                _cancellation = completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
            }
            // Journal the one owned task before calling the cancellation
            // primitive, but never invoke arbitrary callbacks under this gate.
            Task cancellation;
            try { cancellation = _lifetime.CancelAsync(); }
            catch (Exception failure) { completion.TrySetException(failure); return; }
            var observer = ObserveCancellationAsync(cancellation, completion);
            lock (_cancellationGate) _cancellationObserver = observer;
        }

        private static async Task ObserveCancellationAsync(Task cancellation, TaskCompletionSource completion)
        {
            try { await cancellation; completion.TrySetResult(); }
            catch (Exception failure)
            {
                // The retained completion represents the whole native callback
                // set; this observation task cannot escape with a hidden fault.
                if (cancellation.Exception is { } aggregate)
                    completion.TrySetException(aggregate.InnerExceptions);
                else completion.TrySetException(failure);
            }
        }

        private async Task RetireControlsAsync()
        {
            Task timer;
            Task parent;
            try { timer = _timer?.DisposeAsync().AsTask() ?? Task.CompletedTask; }
            catch (Exception failure) { timer = Task.FromException(failure); }
            try { parent = _parent.DisposeAsync().AsTask(); }
            catch (Exception failure) { parent = Task.FromException(failure); }
            var joined = Task.WhenAll(timer, parent);
            try { await joined; }
            catch (Exception) when (joined.Exception is not null) { throw joined.Exception; }
        }

        private async Task SettleAfterControlRetirementAsync()
        {
            Exception? controlFailure = null;
            _controlRetirement ??= RetireControlsAsync();
            try { await _controlRetirement; }
            catch (Exception failure) { controlFailure = failure; }
            // Timer and caller registrations have now joined before capturing
            // the final cancellation task; no later callback can create work.
            Task[] cancellation;
            lock (_cancellationGate) cancellation = [_cancellation?.Task ?? Task.CompletedTask,
                _cancellationObserver ?? Task.CompletedTask];
            await OwnedTaskSettlement.CancelAndJoinAsync(_lifetime,
                Tasks.Select(ObserveOwnShutdownAsync).Concat(cancellation), controlFailure);
        }

        internal async Task ReleaseAsync()
        {
            _controlRetirement ??= RetireControlsAsync();
            using var deadline = new CancellationTokenSource(CleanupTimeout);
            await _controlRetirement.WaitAsync(deadline.Token);
            Task[] cancellation;
            lock (_cancellationGate) cancellation = [_cancellation?.Task ?? Task.CompletedTask,
                _cancellationObserver ?? Task.CompletedTask];
            await Task.WhenAll(cancellation).WaitAsync(deadline.Token);
            ReleaseResources();
        }

        private void ReleaseResources()
        {
            if (_released) return;
            if (!Tasks.All(task => task.IsCompleted) || _attempted && (!_associated || !_process.HasExited)
                || _settlement is { IsCompleted: false })
                throw new InvalidOperationException("Codex version probe resources are still owned by active work.");
            var failures = new List<Exception>();
            foreach (var stream in new IDisposable?[] { _stdinWriter, _stdoutReader, _stderrReader })
            {
                try { stream?.Dispose(); }
                catch (Exception failure) { failures.Add(failure); }
            }
            if (failures.Count != 0) throw new AggregateException(failures);
            _process.Dispose();
            _lifetime.Dispose();
            _released = true;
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
