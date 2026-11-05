using System.Text.Json;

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
    private const int MaximumBytes = NativeAuthenticationScopeFile.MaximumBytes;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly NativeAuthenticationScopeFile _file = new(settings.HomePath, "Codex");
    private State? _state;
    private Guid? _activeAttempt;
    private int _users;
    private bool _diagnosticInspection;
    private Exception? _failure;
    internal string FilePath => _file.FilePath;

    internal CodexAuthenticationScopeStore(CodexSettings settings, Action<string> synchronizeDirectory) : this(settings)
    {
        _file = new(settings.HomePath, "Codex", synchronizeDirectory ?? throw new ArgumentNullException(nameof(synchronizeDirectory)));
    }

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
            await using var stream = _file.OpenRead();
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
        try
        {
            await _file.PublishAsync(JsonSerializer.SerializeToUtf8Bytes(new
            { version = 1, generation = next.Generation, pending = next.Pending?.ToString("D") }));
            _state = next;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or AggregateException or PlatformNotSupportedException)
        {
            _failure = exception;
            throw new CodexAppServerProtocolException("Codex authentication scope could not be durably committed.", exception);
        }
    }

    private void ThrowIfFailed()
    {
        if (_failure is not null)
            throw new CodexAppServerProtocolException("Codex authentication scope persistence is unavailable.", _failure);
    }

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
