using System.Globalization;

internal sealed record ExecutionPressure(
    ulong MemoryBytes, ulong MemoryLimitBytes, long MemoryEpisode,
    int ThrottledPeriodsPercent, long CpuEpisode)
{
    internal bool IsValid => MemoryEpisode >= 0 && CpuEpisode >= 0
        && ThrottledPeriodsPercent is >= 0 and <= 100
        && (MemoryEpisode == 0 || MemoryLimitBytes is > 0 and < ulong.MaxValue);
}

/// <summary>One sampler per execution process. Its counters and episodes never cross a generation.</summary>
internal sealed class ExecutionPressureSampler(Func<string, string?> read, TimeProvider time) : BackgroundService
{
    private readonly object _gate = new();
    private ExecutionPressure? _sample;
    private long _timestamp;
    private (ulong Periods, ulong Throttled, long At)? _cpu;
    private bool _memoryHigh;
    private bool _cpuHigh;
    private long _memoryEpisode;
    private long _cpuEpisode;

    internal static ExecutionPressureSampler ForContainer()
    {
        static string? ReadBounded(string path)
        {
            try
            {
                using var stream = File.OpenText(path);
                Span<char> buffer = stackalloc char[8193];
                var count = stream.ReadBlock(buffer);
                return count < buffer.Length ? new string(buffer[..count]) : null;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
        }

        // The execution image owns a private cgroup namespace. Other layouts
        // cannot be sampled by reading the mount root as if it were this container.
        var isPrivateRoot = OperatingSystem.IsLinux()
            && ReadBounded("/proc/self/cgroup")?.TrimEnd() == "0::/"
            && Parse(ReadBounded("/sys/fs/cgroup/memory.max")) is > 0 and < ulong.MaxValue;
        return new(name => isPrivateRoot ? ReadBounded("/sys/fs/cgroup/" + name) : null, TimeProvider.System);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1), time);
        do { Read(); }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    internal ExecutionPressure Read()
    {
        lock (_gate)
        {
            var now = time.GetTimestamp();
            if (_sample is { } cached && time.GetElapsedTime(_timestamp, now) < TimeSpan.FromSeconds(1))
                return cached;

            var current = Parse(read("memory.current"));
            var limit = Parse(read("memory.max"));
            var inactive = Counter(read("memory.stat"), "inactive_file") ?? 0;
            ulong? working = current is { } bytes && bytes >= inactive ? bytes - inactive : null;
            if (working is { } used && limit is > 0 and < ulong.MaxValue)
            {
                // Match the existing idle language server high-water mark, with
                // a lower clear threshold to avoid repeated notices during reclaim.
                var ratio = (decimal)used / limit.Value;
                if (!_memoryHigh && ratio >= 0.8m) { _memoryHigh = true; _memoryEpisode++; }
                else if (_memoryHigh && ratio <= 0.7m) _memoryHigh = false;
            }

            var stats = read("cpu.stat");
            var periods = Counter(stats, "nr_periods");
            var throttled = Counter(stats, "nr_throttled");
            var percent = 0;
            var measuredCpu = false;
            if (periods is { } p && throttled is { } t)
            {
                if (_cpu is { } previous && p >= previous.Periods && t >= previous.Throttled
                    && time.GetElapsedTime(previous.At, now) <= TimeSpan.FromSeconds(10))
                {
                    var total = p - previous.Periods;
                    var limited = t - previous.Throttled;
                    if (total == 0 || total >= 10)
                    {
                        measuredCpu = limited <= total;
                        if (measuredCpu && total != 0) percent = (int)(100m * limited / total);
                        _cpu = (p, t, now);
                    }
                }
                else _cpu = (p, t, now);
            }
            else _cpu = null;

            // This is quota throttling, not host utilization or the percentage
            // of wall time lost. CPU never changes execution admission.
            if (measuredCpu)
            {
                if (!_cpuHigh && percent >= 50) { _cpuHigh = true; _cpuEpisode++; }
                else if (_cpuHigh && percent <= 25) _cpuHigh = false;
            }

            _timestamp = now;
            return _sample = new(working ?? 0, limit ?? 0,
                _memoryHigh && working.HasValue && limit is > 0 and < ulong.MaxValue ? _memoryEpisode : 0,
                percent, _cpuHigh && measuredCpu ? _cpuEpisode : 0);
        }
    }

    private static ulong? Parse(string? text) =>
        ulong.TryParse(text?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var value) ? value : null;

    private static ulong? Counter(string? text, string key)
    {
        if (text is null) return null;
        foreach (var line in text.Split('\n'))
            if (line.StartsWith(key + " ", StringComparison.Ordinal))
                return Parse(line[(key.Length + 1)..]);
        return null;
    }
}

/// <summary>
/// Best-effort, per-run delivery as a note on a tool result (<see cref="ToolResultNotes"/>). Passive access never acquires or
/// starts a runtime.
/// </summary>
internal sealed class ExecutionPressureNotice(IOwnerRuntimes? owners, Guid owner)
{
    private IExecRuntime? _runtime;
    private long _memory;
    private long _cpu;
    private bool _unsupported;

    // The notes stay in the context, so each subject has a bound per run and window: a model told this often gains nothing more.
    internal const int MaximumNotesPerSubject = 8;

    internal sealed record Candidate(IExecRuntime Runtime, long MemoryEpisode, long CpuEpisode, ToolResultNoteKind Kind, string Text);

    /// <summary>The note due now, or null. <paramref name="sent"/>: the run's notes in this window.</summary>
    internal async Task<Candidate?> ReadAsync(IReadOnlyList<ToolResultNoteKind> sent, CancellationToken cancellationToken)
    {
        var memoryAllowed = sent.Count(kind => kind is ToolResultNoteKind.MemoryPressure or ToolResultNoteKind.MemoryAndCpuPressure) < MaximumNotesPerSubject;
        var cpuAllowed = sent.Count(kind => kind is ToolResultNoteKind.CpuPressure or ToolResultNoteKind.MemoryAndCpuPressure) < MaximumNotesPerSubject;
        if (!memoryAllowed && !cpuAllowed) return null;
        var runtime = owners?.TryRunning(owner);
        if (!ReferenceEquals(runtime, _runtime))
        {
            _runtime = runtime;
            _memory = _cpu = 0;
            _unsupported = false;
        }
        if (runtime is null || _unsupported) return null;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromMilliseconds(200));
        ExecutionPressure? pressure;
        try { pressure = await runtime.GetExecutionPressureAsync(deadline.Token); }
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidOperationException or System.Text.Json.JsonException
            || error is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        if (!ReferenceEquals(runtime, owners?.TryRunning(owner))) return null;
        if (pressure is null) { _unsupported = true; return null; }

        // The note stays on this result in later requests, so it says when it was true.
        string? memory = null, cpu = null;
        if (memoryAllowed && pressure.MemoryEpisode > _memory)
        {
            memory = FormattableString.Invariant(
                $"Harness local execution container (shared by this account) memory pressure: about {pressure.MemoryBytes / 1_048_576} MiB working set against a {pressure.MemoryLimitBytes / 1_048_576} MiB limit. Close unused Playwright sessions with playwright_page close and inspect or cancel unneeded background jobs with exec_history and exec_cancel when those tools are available. Avoid overlapping memory-heavy work.");
        }
        if (cpuAllowed && pressure.CpuEpisode > _cpu)
            cpu = FormattableString.Invariant($"Harness execution CPU quota throttled {pressure.ThrottledPeriodsPercent}% of recently sampled bandwidth periods. Reduce parallel work if possible.");
        if (memory is null && cpu is null) return null;
        return new Candidate(runtime, pressure.MemoryEpisode, pressure.CpuEpisode,
            memory is null ? ToolResultNoteKind.CpuPressure : cpu is null ? ToolResultNoteKind.MemoryPressure : ToolResultNoteKind.MemoryAndCpuPressure,
            ReadingPrefix + string.Join(' ', new[] { memory, cpu }.OfType<string>()));
    }

    internal bool IsCurrent(Candidate candidate) => ReferenceEquals(candidate.Runtime, owners?.TryRunning(owner));

    internal void Delivered(Candidate candidate)
    {
        if (!ReferenceEquals(candidate.Runtime, _runtime)) return;
        _memory = Math.Max(_memory, candidate.MemoryEpisode);
        _cpu = Math.Max(_cpu, candidate.CpuEpisode);
    }

    internal const string NoteKey = "harness_execution_pressure";
    internal const string ReadingPrefix = "Reading taken with this result; it may have changed since. ";
}
