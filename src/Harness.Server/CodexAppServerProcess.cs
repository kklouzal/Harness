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
    // Native app-server startup can refresh and persist credentials before
    // initialization or a caller's first request. Synthetic protocol processes
    // must declare their own capability explicitly.
    bool MayPersistCredentials { get; }
    Stream StandardInput { get; }
    Stream StandardOutput { get; }
    Stream StandardError { get; }
    bool HasExited { get; }
    int? ExitCode { get; }
    Task WaitForExitAsync(CancellationToken cancellationToken);
    void Kill();
    void CloseStandardInput() => StandardInput.Close();
}

internal sealed class CodexAppServerProcessStartupException(
    string message, Exception? failure = null, Task? retirement = null, object? ownership = null)
    : CodexAppServerProtocolException(message, failure)
{
    internal Task Retirement { get; } = retirement ?? Task.CompletedTask;
    internal object? RetainedOwnership { get; } = ownership;
}

internal sealed class CodexAppServerProcessFactory : ICodexAppServerProcessFactory, IAsyncDisposable
{
    private readonly object _gate = new();
    private readonly Action<ProcessStartInfo>? _configureStartInfo;
    private FailedStartOwner? _failedStart;
    private bool _disposed;

    public CodexAppServerProcessFactory() { }
    internal CodexAppServerProcessFactory(Action<ProcessStartInfo> configureStartInfo) =>
        _configureStartInfo = configureStartInfo;
    private static readonly string[] InheritedEnvironmentAllowlist =
    [
        "PATH",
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
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_failedStart is { } previous)
            {
                if (!previous.Rejoined)
                    throw new CodexAppServerProcessStartupException(
                        "Codex attempted startup remains quarantined; replacement is blocked.", previous.Failure, previous.Retirement, previous);
                _failedStart = null;
            }
            var info = BuildStartInfo(options);
            _configureStartInfo?.Invoke(info);
            NativeProcessSignals.Stamp(info);
            var process = new Process { StartInfo = info, EnableRaisingEvents = true };
            var result = new SystemCodexAppServerProcess(process);
            // Publish the owner before the externally controlled Start boundary.
            var owner = _failedStart = new FailedStartOwner(process);
            try
            {
                if (!process.Start()) throw new InvalidOperationException("Codex app-server process could not be started.");
                result.CaptureStreams();
                _failedStart = null; // Returned wrapper owns the successful association.
                return result;
            }
            catch (Exception failure)
            {
                owner.Failure = failure;
                owner.BeginRetirement();
                throw new CodexAppServerProcessStartupException(
                    "Codex startup failed; its attempted process remains owned until qualified retirement.", failure, owner.Retirement, owner);
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        FailedStartOwner? owner;
        lock (_gate) { _disposed = true; owner = _failedStart; }
        if (owner is null) return;
        try { await owner.Retirement.WaitAsync(CodexAppServerClient.DefaultRequestTimeout); }
        catch (Exception failure)
        {
            throw new CodexAppServerProcessStartupException("Codex attempted process cleanup failed or remains owned.",
                new AggregateException(owner.Failure!, failure), owner.Retirement);
        }
        if (!owner.Rejoined)
            throw new CodexAppServerProcessStartupException("Codex attempted process retirement remains unqualified.", owner.Failure);
    }

    private sealed class FailedStartOwner(Process process)
    {
        private int _rejoined;
        private readonly List<Task> _readers = new(2);
        private readonly List<Exception> _cleanupFailures = new(4);
        private readonly List<IDisposable> _streams = new(3);
        internal Exception? Failure { get; set; }
        internal Task Retirement { get; private set; } = Task.CompletedTask;
        internal bool Rejoined => Volatile.Read(ref _rejoined) != 0;
        internal Process Process => process;
        internal void BeginRetirement() => Retirement = ObserveRetirementAsync();

        private async Task ObserveRetirementAsync()
        {
            try { await RetireAsync(); }
            catch (Exception failure)
            {
                _cleanupFailures.Add(failure);
                Failure = new AggregateException([Failure!, .. _cleanupFailures]);
            }
        }

        private async Task RetireAsync()
        {
            await Task.Yield();
            // Missing association after an attempted launch is not no-child
            // proof. Retain the Process and quarantine this factory instance.
            try { _ = process.Id; }
            catch (InvalidOperationException failure) when (failure is not ObjectDisposedException)
            { Failure = new AggregateException(Failure!, failure); return; }
            InstallReader(() => process.StandardOutput);
            InstallReader(() => process.StandardError);
            try { var input = process.StandardInput; _streams.Add(input); input.Close(); }
            catch (Exception failure) { _cleanupFailures.Add(failure); }
            // No Kill: startup can already have detached credential refreshes.
            try { await process.WaitForExitAsync(); }
            catch (Exception failure)
            { _cleanupFailures.Add(failure); Failure = new AggregateException([Failure!, .. _cleanupFailures]); return; }
            if (!process.HasExited)
            {
                _cleanupFailures.Add(new InvalidOperationException("Codex startup retirement did not establish physical exit."));
                Failure = new AggregateException([Failure!, .. _cleanupFailures]);
                return;
            }
            var normal = process.ExitCode == 0;
            var drains = Task.WhenAll(_readers);
            try { await drains; }
            catch (Exception failure)
            { _cleanupFailures.Add((Exception?)drains.Exception ?? failure); }
            foreach (var stream in _streams)
            {
                try { stream.Dispose(); }
                catch (Exception failure) { _cleanupFailures.Add(failure); }
            }
            if (_cleanupFailures.Count != 0)
            {
                Failure = new AggregateException([Failure!, .. _cleanupFailures]);
                return;
            }
            try { process.Dispose(); }
            catch (Exception failure) { _cleanupFailures.Add(failure); }
            if (_cleanupFailures.Count != 0) Failure = new AggregateException([Failure!, .. _cleanupFailures]);
            if (normal && _cleanupFailures.Count == 0) Volatile.Write(ref _rejoined, 1);

            void InstallReader(Func<StreamReader> read)
            {
                try { var reader = read(); _streams.Add(reader); _readers.Add(DrainAsync(reader.BaseStream)); }
                // On a known associated Start failure these wrappers may never
                // have initialized. There is no installed consumer to abandon.
                catch (InvalidOperationException failure) when (failure is not ObjectDisposedException) { }
                catch (Exception failure) { _cleanupFailures.Add(failure); }
            }
        }

        private static async Task DrainAsync(Stream stream)
        {
            var buffer = new byte[4_096];
            while (await stream.ReadAsync(buffer) != 0) { }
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
        public bool MayPersistCredentials => true;
        private StreamWriter? _input;
        private StreamReader? _output;
        private StreamReader? _error;
        internal void CaptureStreams()
        {
            _input = process.StandardInput;
            _output = process.StandardOutput;
            _error = process.StandardError;
        }
        public Stream StandardInput => _input!.BaseStream;
        public Stream StandardOutput => _output!.BaseStream;
        public Stream StandardError => _error!.BaseStream;
        public bool HasExited => process.HasExited;
        public int? ExitCode => process.HasExited ? process.ExitCode : null;
        public Task WaitForExitAsync(CancellationToken cancellationToken) =>
            process.WaitForExitAsync(cancellationToken);
        public void CloseStandardInput() => _input!.Close();
        public void Kill()
        {
            if (!process.HasExited) _ = NativeProcessSignals.KillTree(process);
        }
        public async ValueTask DisposeAsync()
        {
            // The connection joins every issued IO consumer before calling us.
            // Process.Dispose alone does not close externally exposed pipes.
            await process.WaitForExitAsync();
            if (!process.HasExited) throw new InvalidOperationException("Codex process pipe disposal requires actual exit.");
            var failures = new List<Exception>();
            foreach (var stream in new IDisposable?[] { _input, _output, _error })
            {
                try { stream?.Dispose(); }
                catch (Exception failure) { failures.Add(failure); }
            }
            if (failures.Count != 0) throw new AggregateException(failures);
            try { process.Dispose(); }
            catch (Exception failure) { failures.Add(failure); }
            if (failures.Count != 0) throw new AggregateException(failures);
        }
    }
}
