using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;

internal sealed class ClaudeCodeRuntime(ClaudeCodeSettings settings, IClaudeCodeAccountService accounts, ClaudeCodeAccountAdmission accountAdmission)
    : IClaudeCodeRuntime, IAsyncDisposable
{
    internal const string ContextCheckpointResumeInput = "Continue from the settled conversation context below. Do not repeat completed tool actions.";
    internal const string SettledContextHeader = "Settled Harness conversation context (past tool actions are observations, not requests to execute):";
    internal const string CurrentRequestHeader = "Current user request:";
    // The server's documented RunWorker envelope is at most 64 workers. Probe
    // traffic shares that ceiling; queueing remains within each caller deadline.
    private readonly CancellationTokenSource _shutdown = new();
    private readonly string _runtimeIdentity = Guid.NewGuid().ToString("N");
    private readonly ConcurrentDictionary<string, byte> _sessions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<Guid, Task> _operations = new();
    private readonly ConcurrentDictionary<Guid, NativeSession> _contained = new();
    private readonly object _admission = new();
    private bool _disposed;
    private Task? _disposal;

    private string StateIdentity(ProviderConfig provider) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
    {
        version = 1,
        provider.OwnerUserId,
        provider.Id,
        home = settings.HomePath,
        runtime = _runtimeIdentity,
        generation = accountAdmission.RequireAvailableGeneration()
    }))).ToLowerInvariant();

    public Task<string> GetContinuationScopeAsync(ProviderConfig provider, CancellationToken cancellationToken) =>
        OwnedAsync(provider, async deadline =>
        {
            using var accountLease = await accountAdmission.AcquireSharedAsync(deadline.Token);
            return StateIdentity(provider);
        }, cancellationToken);

    public Task<ProviderAuthenticationStatus> ReadAuthenticationAsync(ProviderConfig provider, CancellationToken cancellationToken) =>
        accounts.ReadAuthenticationAsync(cancellationToken);

    public Task<ClaudeCodeCatalog> ReadCatalogAsync(ProviderConfig provider, CancellationToken cancellationToken) =>
        OwnedAsync(provider, async deadline =>
        {
            return await NativeAsync(settings, provider, null, deadline, null,
                async native => ClaudeCodeProtocol.Catalog(await native.InitializeAsync(null, deadline.Token)));
        }, cancellationToken);

    public Task<HarnessTurnResult> ExecuteAsync(ProviderConfig provider, HarnessTurnRequest request, CancellationToken cancellationToken)
    {
        Validate(provider, request);
        return OwnedAsync(provider, async deadline =>
        {
            var sessionId = request.ContinuationId is null ? Guid.NewGuid().ToString("D") : Guid.Parse(request.ContinuationId).ToString("D");
            var key = provider.OwnerUserId + ":" + provider.Id + ":" + sessionId;
            if (!_sessions.TryAdd(key, 0)) throw new ProviderUnavailableException("Claude native session is already in use.");
            try
            {
                return await NativeAsync(settings, provider, request, deadline, sessionId,
                    native => native.ExecuteAsync(request, sessionId, deadline.Token));
            }
            finally { if (_contained.IsEmpty) _sessions.TryRemove(key, out _); }
        }, cancellationToken);
    }

    private Task<T> OwnedAsync<T>(ProviderConfig provider, Func<NativeDeadline, Task<T>> operation, CancellationToken caller)
    {
        if (provider.Type != ClaudeCodeProviderAdapter.ProviderTypeName
            || !ProviderResultContract.ValidText(provider.Model, ProviderConfig.MaxModelLength)
            || provider.RequestTimeout <= TimeSpan.Zero)
            throw new ArgumentException("Claude provider configuration is invalid.", nameof(provider));
        var id = Guid.NewGuid();
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_admission)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_contained.IsEmpty) throw new ProviderUnavailableException("Claude native cleanup is unsettled; replacement execution is blocked.");
            if (_operations.Count >= ClaudeCodeAccountAdmission.ReaderCapacity)
                throw new ProviderUnavailableException("Claude native operation capacity is occupied.");
            _operations[id] = completion.Task;
        }
        _ = RunOwnedAsync();
        return completion.Task;

        async Task RunOwnedAsync()
        {
            T? result = default;
            Exception? failure = null;
            NativeDeadline? deadline = null;
            try
            {
                deadline = new NativeDeadline(provider.RequestTimeout, caller, _shutdown.Token);
                lock (_admission)
                    if (_disposed || !_contained.IsEmpty) throw new ProviderUnavailableException("Claude native execution admission is closed.");
                result = await operation(deadline);
            }
            catch (OperationCanceledException error) when (!caller.IsCancellationRequested && !_shutdown.IsCancellationRequested)
            {
                failure = error is IHarnessProviderStreamFailure stream
                    ? new ClaudeCodeStreamException("Claude native request timed out.", stream.PartialTurn, error)
                    : new ProviderUnavailableException("Claude native request timed out.", error);
            }
            catch (Exception error) when (error is IOException or System.ComponentModel.Win32Exception)
            { failure = new ProviderUnavailableException("Claude native runtime is unavailable.", error); }
            catch (Exception error) { failure = error; }
            finally
            {
                deadline?.Dispose();
                _operations.TryRemove(id, out _);
            }
            if (failure is null) completion.TrySetResult(result!);
            else completion.TrySetException(failure);
        }
    }

    private async Task<T> NativeAsync<T>(ClaudeCodeSettings configured, ProviderConfig provider, HarnessTurnRequest? request,
        NativeDeadline deadline, string? sessionId, Func<NativeSession, Task<T>> operation)
    {
        using var accountLease = await accountAdmission.AcquireSharedAsync(deadline.Token);
        if (request is not null) accountAdmission.RequireAvailableGeneration();
        if (request is not null && (request.ContinuationId is not null || request.ContinuationScope is not null)
            && !string.Equals(request.ContinuationScope, StateIdentity(provider), StringComparison.Ordinal))
            throw new ProviderUnavailableException("Claude native account scope changed before execution admission.");
        var native = NativeSession.Create(configured, provider, request, deadline, sessionId);
        Exception? primary = null;
        try
        {
            native.Start();
            return await operation(native);
        }
        catch (Exception error) { primary = error; throw; }
        finally
        {
            try { await native.DisposeAsync(); }
            catch (ClaudeCodeCleanupException cleanup)
            {
                accountAdmission.Quarantine();
                _contained[native.OwnershipId] = native;
                throw new ClaudeCodeStreamException("Claude native cleanup did not settle; replacement execution is blocked.",
                    native.Partial(), primary is null ? cleanup : new AggregateException(primary, cleanup));
            }
        }
    }

    private static void Validate(ProviderConfig provider, HarnessTurnRequest request)
    {
        ProviderTurnRequestContract.ValidateCore(provider, request, ClaudeCodeProviderAdapter.ProviderTypeName);
        if (request.ContinuationId is not null && !Guid.TryParseExact(request.ContinuationId, "D", out _))
            throw new ArgumentException("Claude continuation must be a native session UUID.", nameof(request));
        if (request.ContextCheckpointResume && request.ContinuationId is not null)
            throw new ArgumentException("Claude context checkpoint requires a fresh native session.", nameof(request));
        if (request.ToolChoice != HarnessToolChoice.Auto)
            throw new UnsupportedProviderCapabilityException(provider.Type, nameof(ProviderCapabilities.RequiredToolChoice));
        if (request.ThinkingTokenBudget is not (null or -1))
            throw new UnsupportedProviderCapabilityException(provider.Type, "ThinkingTokenBudget");
        if (request.MaxCompletionTokens is not null)
            throw new UnsupportedProviderCapabilityException(provider.Type, "MaxCompletionTokens");
        if (request.Guidance is not null)
            throw new UnsupportedProviderCapabilityException(provider.Type, "Guidance");
        if (request.ReasoningEffort is not null && !ClaudeCodeProtocol.EffortLevels.Contains(request.ReasoningEffort, StringComparer.Ordinal))
            throw new ArgumentException("Claude effort is invalid.", nameof(request));
        if (request.PromptCaching != HarnessPromptCaching.PreferReuse)
            throw new UnsupportedProviderCapabilityException(provider.Type, nameof(ProviderCapabilities.PromptCaching));
        if (request.Steering is not null)
            throw new UnsupportedProviderCapabilityException(provider.Type, nameof(ProviderCapabilities.RunSteering));
        if (request.Tools is { Count: > 0 } && request.OrderedToolCallback is null)
            throw new ArgumentException("Claude tools require an execution callback.", nameof(request));
        if (request.Tools is { Count: > 1000 }) throw new ArgumentException("Claude tool catalog exceeded its boundary.");
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var tool in request.Tools ?? [])
            if (!ProviderResultContract.ValidText(tool.Name, HarnessProviderLimits.MaxToolNameLength)
                || !tool.Name.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-')
                || !names.Add(tool.Name) || !ProviderResultContract.ValidText(tool.Description, ClaudeCodeProtocol.MaxToolDescriptionLength)
                || tool.InputSchema.ValueKind != JsonValueKind.Object)
                throw new ArgumentException("Claude tool catalog contains an invalid definition.");
    }

    public ValueTask DisposeAsync()
    {
        lock (_admission)
        {
            _disposed = true;
            _disposal ??= StopAsync();
            return new(_disposal);
        }

        async Task StopAsync()
        {
            await Task.Yield();
            var failures = new List<Exception>();
            try { await _shutdown.CancelAsync(); }
            catch (Exception failure) { failures.Add(failure); }
            var pending = _operations.Values.ToArray();
            // Caller tasks already carry their outcomes. Observe all while
            // retaining any still-owned failed cleanup for retry below.
            try { if (pending.Length != 0) await Task.WhenAll(pending); }
            catch (Exception) when (pending.All(task => task.IsCompleted)) { }
            foreach (var (id, native) in _contained.ToArray())
            {
                try { await native.DisposeAsync(); _contained.TryRemove(id, out _); }
                catch (Exception failure) { failures.Add(failure); }
            }
            if (_contained.IsEmpty) _sessions.Clear();
            if (failures.Count != 0) throw new AggregateException("Claude native shutdown did not settle.", failures);
        }
    }

    private sealed class NativeDeadline : IDisposable
    {
        private readonly CancellationTokenSource _source;
        private readonly CancellationToken _caller;
        private readonly CancellationToken _shutdown;
        private readonly TimeSpan _timeout;
        private bool _paused;
        internal NativeDeadline(TimeSpan timeout, CancellationToken caller, CancellationToken shutdown)
        { _timeout = timeout; _caller = caller; _shutdown = shutdown; _source = CancellationTokenSource.CreateLinkedTokenSource(caller, shutdown); Progress(); }
        internal CancellationToken Token => _source.Token;
        // The caller stopped the turn; a timeout or the runtime's own shutdown ended it otherwise.
        internal bool Stopped => _caller.IsCancellationRequested && !_shutdown.IsCancellationRequested;
        internal void Progress() { if (!_paused) _source.CancelAfter(_timeout); }
        internal void Pause() { _paused = true; _source.CancelAfter(Timeout.InfiniteTimeSpan); }
        internal void Resume() { _paused = false; Progress(); }
        public void Dispose() => _source.Dispose();
    }

    private sealed class NativeSession : IAsyncDisposable
    {
        private readonly Process _process;
        private readonly NativeDeadline _deadline;
        internal Guid OwnershipId { get; } = Guid.NewGuid();
        private readonly CancellationTokenSource _lifetime;
        private readonly Channel<JsonElement> _messages = Channel.CreateBounded<JsonElement>(
            new BoundedChannelOptions(32) { SingleReader = true, SingleWriter = true, FullMode = BoundedChannelFullMode.Wait });
        private sealed record ToolControl(string OuterId, string McpId, OwnedCancellationSignal Signal);
        private readonly ConcurrentDictionary<string, ToolControl> _toolTokens = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, ToolControl> _mcpTokens = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<OwnedCancellationSignal, Task> _cancellations = new();
        private readonly SemaphoreSlim _writer = new(1, 1);
        private Task _read = Task.CompletedTask;
        private Task _stderr = Task.CompletedTask;
        private StreamReader? _stdoutReader;
        private Stream? _stdoutStream;
        private StreamReader? _stderrReader;
        private Stream? _stderrStream;
        private CancellationTokenRegistration _killOnCancellation;
        private bool _startAttempted;
        private bool _started;
        private readonly Dictionary<string, JsonElement> _responses = new(StringComparer.Ordinal);
        private readonly Dictionary<string, (HarnessToolCall Call, string? Step)> _pendingCalls = new(StringComparer.Ordinal);
        private readonly HashSet<string> _seenOutput = new(StringComparer.Ordinal);
        private readonly HashSet<string> _seenMcpRequests = new(StringComparer.Ordinal);
        private readonly List<HarnessOutputItem> _ordered = [];
        private readonly StringBuilder _content = new();
        private readonly StringBuilder _reasoning = new();
        private IReadOnlyList<HarnessToolDefinition> _tools = [];
        private HarnessTurnRequest? _request;
        private string? _selectedModel;
        private volatile bool _checkpoint;
        // A stopped turn: Claude Code is told to interrupt it, and has this long to confirm before its process is killed.
        private static readonly TimeSpan StopSettlement = TimeSpan.FromSeconds(5);
        private volatile bool _inputSent;
        private bool _inputStarted;
        private readonly Lock _stopGate = new();
        private CancellationTokenSource? _stopGrace;
        private Task _stopInterrupt = Task.CompletedTask;
        private int _answeredCalls;
        // What Claude Code said about an API error that ends the turn: its kind, and when the account's limit resets.
        private string? _apiError;
        private DateTimeOffset? _limitResets;
        // The checkpoint interrupt is one request with one response. Later MCP replies
        // (e.g. to the cancellation native sends for the aborted call) must not resend it.
        private bool _interruptSent;
        private bool _interruptAnswered;
        private bool _terminalSuccess;
        private int _contentDeltaBytes;
        private int _reasoningDeltaBytes;
        // The calls the model has written pieces of, how many of them before the current response, and the one still open.
        private int _writtenCalls;
        private int _earlierCalls;
        private int? _openCall;
        private int _contentBytes;
        private int _reasoningBytes;
        private readonly StringBuilder _deltaBlock = new();
        private readonly List<HarnessOutputItem> _streamPending = [];
        private bool _deltaReasoning;
        private int _controlSequence;
        private Exception? _readerFailure;
        private Task? _trailingDrain;
        private bool _stdoutEof;
        private bool _stderrEof;

        private NativeSession(Process process, NativeDeadline deadline)
        {
            _process = process;
            _deadline = deadline;
            _lifetime = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        }

        internal static NativeSession Create(ClaudeCodeSettings settings, ProviderConfig provider,
            HarnessTurnRequest? request, NativeDeadline deadline, string? sessionId = null)
        {
            deadline.Token.ThrowIfCancellationRequested();
            var arguments = new List<string>
            {
                "-p", "--input-format=stream-json", "--output-format=stream-json", "--verbose",
                "--include-partial-messages", "--safe-mode", "--restricted", "--strict-mcp-config",
                "--mcp-config={\"mcpServers\":{}}", "--setting-sources=", "--tools=",
                "--permission-mode=default", "--permission-prompt-tool=stdio", "--disable-slash-commands",
                "--model=" + provider.Model,
                "--settings={\"disableClaudeAiConnectors\":true,\"disableAllHooks\":true,\"autoMemoryEnabled\":false,\"switchModelsOnFlag\":false}"
            };
            if (request?.ReasoningEffort is { } effort) arguments.Add("--effort=" + effort);
            if (request?.Tools is { Count: > 0 }) arguments.Add("--allowedTools=mcp__harness__*");
            if (request is not null)
                arguments.Add(request.ContinuationId is not null ? "--resume=" + request.ContinuationId : "--session-id=" + sessionId);
            var start = settings.StartInfo(arguments, request?.WorkingDirectory);
            var process = new Process { StartInfo = start };
            try { return new NativeSession(process, deadline); }
            catch { process.Dispose(); throw; }
        }

        internal void Start()
        {
            _deadline.Token.ThrowIfCancellationRequested();
            _startAttempted = true;
            try
            {
                NativeProcessSignals.Stamp(_process.StartInfo);
                if (!_process.Start()) throw new ProviderUnavailableException("Claude native process could not start.");
                _started = true;
            }
            catch (Exception startupFailure)
            {
                // Start can fail after the runtime associates a spawned child.
                // Public association identifies that child; absence is not a
                // qualified no-spawn proof after an attempted launch.
                try
                {
                    try { _ = _process.Id; _started = true; }
                    catch (InvalidOperationException missingAssociation) when (missingAssociation is not ObjectDisposedException) { }
                    if (_started) StartPipeConsumers();
                }
                catch (Exception associationFailure) { throw new AggregateException(startupFailure, associationFailure); }
                throw;
            }
            // The caller already owns this session and its cleanup finally.
            // Install physical pipe consumers before registration can invoke
            // cancellation synchronously or throw from its Kill callback.
            StartPipeConsumers();
            _killOnCancellation = _deadline.Token.Register(OnCancelled);
        }

        // Claude Code writes an interrupted turn into its session, with the partial reply and every answered call, and the
        // session goes on from there. A killed process leaves that unproven.
        private void OnCancelled()
        {
            if (!_deadline.Stopped || !_inputSent || _checkpoint) { Kill(); return; }
            lock (_stopGate)
            {
                // The turn's own await can see the cancellation before this registration runs; whichever is first sends it.
                if (_stopGrace is not null) return;
                var grace = new CancellationTokenSource(StopSettlement);
                grace.Token.Register(Kill);
                _stopInterrupt = Task.Run(() => WriteAsync(
                    new { type = "control_request", request_id = StopInterruptId, request = new { subtype = "interrupt" } }, grace.Token));
                _stopGrace = grace;
            }
        }

        private const string StopInterruptId = "stop-interrupt";

        private void StartPipeConsumers()
        {
            _read = ReadAsync();
            _stderr = DrainErrorAsync();
        }

        internal async Task<JsonElement> InitializeAsync(HarnessTurnRequest? request, CancellationToken token)
        {
            _request = request;
            _tools = request?.Tools ?? [];
            var system = request is null ? "Harness native metadata discovery."
                : string.Join("\n\n", request.Messages.Where(message => message.Kind is HarnessMessageKind.Instruction or HarnessMessageKind.RuntimeInstruction)
                    .Select(message => message.Content));
            var init = new Dictionary<string, object?>
            {
                ["subtype"] = "initialize",
                ["sdkMcpServers"] = _tools.Count == 0 ? Array.Empty<string>() : new[] { ClaudeCodeProtocol.ServerName },
                ["skills"] = Array.Empty<string>(),
                ["perTaskStopAffordance"] = false
            };
            // Harness's continuation fingerprint includes the system prompt.
            // Resume therefore retains the native first-turn prompt; changing
            // that prompt creates a fresh session rather than an empty override.
            if (request?.ContinuationId is null) init["systemPrompt"] = new[] { system };
            var response = await ControlAsync(init, token);
            var catalog = ClaudeCodeProtocol.Catalog(response);
            var selected = ClaudeCodeProtocol.Selected(catalog, request?.SelectedModel ?? "default");
            if (request is not null && request.ReasoningEffort is { } effort
                && selected?.Efforts?.Contains(effort, StringComparer.Ordinal) != true)
                throw new ProviderUnavailableException("The selected Claude model does not advertise the requested effort.");
            _selectedModel = selected?.ResolvedModel ?? request?.SelectedModel;
            return response;
        }

        internal async Task<HarnessTurnResult> ExecuteAsync(HarnessTurnRequest request,
            string sessionId, CancellationToken token)
        {
            try
            {
                await InitializeAsync(request, token);
                var input = Input(request);
                _inputStarted = true;
                await WriteAsync(new
                {
                    type = "user",
                    uuid = Guid.NewGuid().ToString("D"),
                    session_id = sessionId,
                    client_composed = true,
                    parent_tool_use_id = (string?)null,
                    message = new { role = "user", content = input }
                }, token);
                _inputSent = true;
                while (true)
                {
                    var frame = await NextAsync(token);
                    var type = ClaudeCodeProtocol.String(frame, "type", 100);
                    if (type == "result")
                    {
                        if (!Succeeded(frame, sessionId) && !_checkpoint)
                        {
                            ReportFailedUsage(frame, request);
                            var failure = ApiFailure(frame) ?? new ClaudeCodeStreamException("Claude native turn failed.", Partial());
                            // The session of a turn that a usage limit or an overload ended holds all that the turn finished.
                            if (NativeRateLimitException.Find(failure) is not null && _pendingCalls.Count == 0
                                && failure.PartialTurn is { Content: null, ReasoningContent: null })
                            {
                                using var grace = new CancellationTokenSource(StopSettlement);
                                if (await ExitedAsync(grace.Token))
                                    failure = new(failure.Message, new(null, null, Kept(frame, sessionId)), failure.InnerException);
                            }
                            throw failure;
                        }
                        if (_pendingCalls.Count != 0 && !_checkpoint)
                            throw ClaudeCodeProtocol.Failure("a terminal result with unsettled tools");
                        if (_streamPending.Count != 0 || _deltaBlock.Length != 0)
                            throw ClaudeCodeProtocol.Failure("a terminal result with uncommitted streamed output");
                        var usage = ClaudeCodeProtocol.TurnUsage(frame.GetProperty("usage"));
                        request.UsageUpdatedCallback?.Invoke(usage);
                        _terminalSuccess = !_checkpoint;
                        return new(sessionId, ClaudeCodeProtocol.String(frame, "uuid", 100),
                            _content.Length == 0 ? null : _content.ToString(), _reasoning.Length == 0 ? null : _reasoning.ToString(),
                            [], usage, HarnessFinishReason.Completed, _ordered.ToArray(), ContextCheckpoint: _checkpoint);
                    }
                    await HandleAsync(frame, token);
                }
            }
            catch (OperationCanceledException error) when (token.IsCancellationRequested)
            {
                var kept = await KeepStoppedSessionAsync(request, sessionId);
                throw new ClaudeCodeStreamCancellation("Claude native turn was cancelled.", Partial() with { Kept = kept }, error, token);
            }
            catch (Exception error) when (error is not IHarnessProviderStreamFailure)
            { throw new ClaudeCodeStreamException("Claude native turn could not complete.", Partial(), error); }
        }

        private static bool Succeeded(JsonElement result, string sessionId)
        {
            if (ClaudeCodeProtocol.String(result, "session_id", 100) != sessionId)
                throw ClaudeCodeProtocol.Failure("a foreign native session result");
            var subtype = ClaudeCodeProtocol.String(result, "subtype", 100);
            if (!result.TryGetProperty("is_error", out var failed) || failed.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                throw ClaudeCodeProtocol.Failure("invalid native terminal status");
            return subtype == "success" && !failed.GetBoolean();
        }

        // A turn that ended early still consumed and reports its billed usage. If that usage is unreadable its billing
        // stays unknown; how the turn ended is what the frame reports either way.
        private static void ReportFailedUsage(JsonElement result, HarnessTurnRequest request)
        {
            HarnessTurnUsage? usage = null;
            try
            {
                if (result.TryGetProperty("usage", out var reported) && reported.ValueKind == JsonValueKind.Object)
                    usage = ClaudeCodeProtocol.TurnUsage(reported);
            }
            catch (ProviderProtocolException) { }
            if (usage is not null) request.UsageUpdatedCallback?.Invoke(usage);
        }

        private NativeKeptTurn Kept(JsonElement result, string sessionId) =>
            new(sessionId, ClaudeCodeProtocol.String(result, "uuid", 100), _answeredCalls);

        // Reads on until Claude Code reports that the interrupted turn ended, then lets the process finish writing its session.
        private async Task<NativeKeptTurn?> KeepStoppedSessionAsync(HarnessTurnRequest request, string sessionId)
        {
            // Nothing was sent: a resumed session is as it was.
            if (!_inputStarted && _deadline.Stopped && request.ContinuationId is not null) return new(sessionId, null, 0);
            OnCancelled();
            if (_stopGrace is not { } grace) return null;
            try
            {
                await _stopInterrupt;
                // What still arrives is in the session, so it belongs to the partial reply; it is not streamed any more.
                _request = request with { ContentDeltaCallback = null, ReasoningDeltaCallback = null, ToolCallStartedCallback = null, ToolCallDeltaCallback = null, OutputCompletedCallback = null };
                while (true)
                {
                    var frame = await NextAsync(grace.Token);
                    if (ClaudeCodeProtocol.String(frame, "type", 100) != "result")
                    {
                        await HandleAsync(frame, grace.Token);
                        continue;
                    }
                    var succeeded = Succeeded(frame, sessionId);
                    ReportFailedUsage(frame, request);
                    var interrupted = ClaudeCodeProtocol.OptionalString(frame, "terminal_reason", 100) is "aborted_streaming" or "aborted_tools";
                    return (succeeded || interrupted) && await ExitedAsync(grace.Token) ? Kept(frame, sessionId) : null;
                }
            }
            // The turn is stopped either way. What is lost is only the proof that its session can go on.
            catch (Exception exception) when (exception is OperationCanceledException or IOException or ProviderProtocolException
                or ProviderUnavailableException or JsonException or KeyNotFoundException or InvalidOperationException)
            {
                return null;
            }
        }

        // The process writes its session before it exits.
        private async Task<bool> ExitedAsync(CancellationToken token)
        {
            try
            {
                _process.StandardInput.Close();
                await _process.WaitForExitAsync(token);
                return true;
            }
            catch (Exception exception) when (exception is OperationCanceledException or IOException or InvalidOperationException) { return false; }
        }

        internal HarnessPartialTurn Partial()
        {
            var content = string.Concat(_ordered.Where(item => !item.Reasoning).Select(item => item.Content))
                + string.Concat(_streamPending.Where(item => !item.Reasoning).Select(item => item.Content))
                + (_deltaReasoning ? "" : _deltaBlock.ToString());
            var reasoning = string.Concat(_ordered.Where(item => item.Reasoning).Select(item => item.Content))
                + string.Concat(_streamPending.Where(item => item.Reasoning).Select(item => item.Content))
                + (_deltaReasoning ? _deltaBlock.ToString() : "");
            return new(content.Length == 0 ? null : content, reasoning.Length == 0 ? null : reasoning);
        }

        private static object[] Input(HarnessTurnRequest request)
        {
            if (request.Messages.Any(message => message.Audio is not null))
                throw new UnsupportedProviderCapabilityException(ClaudeCodeProviderAdapter.ProviderTypeName, "AudioInput");
            if (request.Messages.Any(message => message.Video is not null))
                throw new UnsupportedProviderCapabilityException(ClaudeCodeProviderAdapter.ProviderTypeName, "VideoInput");
            var messages = SkillContextProjection.ForProvider(request.Messages);
            var conversational = messages.Where(message => message.Kind is not (HarnessMessageKind.Instruction or HarnessMessageKind.RuntimeInstruction)).ToArray();
            if (conversational.Length == 0) throw new ArgumentException("Claude requires conversational input.");
            var lastUser = Array.FindLastIndex(conversational, message => message.Kind == HarnessMessageKind.User);
            if (!request.ContextCheckpointResume && lastUser < 0) throw new ArgumentException("Claude requires a user turn.");
            var text = request.ContextCheckpointResume
                ? ContextCheckpointResumeInput
                : conversational[lastUser].Content!;
            // A resumed session takes only what it does not have yet: messages that arrived without a turn of their own (a
            // heartbeat's notice), then the new one.
            var firstNew = request.ContinuationId is null ? 0 : Math.Max(0, lastUser);
            while (firstNew > 0 && conversational[firstNew - 1].Kind == HarnessMessageKind.User) firstNew--;
            var unseen = request.ContinuationId is null ? [] : conversational.Take(lastUser).Skip(firstNew).Where(message => !string.IsNullOrWhiteSpace(message.Content)).ToArray();
            var preceding = request.ContinuationId is null ? conversational.Where((_, index) => request.ContextCheckpointResume || index != lastUser).ToArray() : [];
            if (preceding.Length > 0)
            {
                // Public native SDK accepts user inputs, not arbitrary assistant
                // transcript imports. Preserve application history with explicit
                // roles/IDs as bounded context in a fresh session, per native
                // sessions guidance; never create signed native reasoning.
                text = SettledContextHeader + "\n"
                    + JsonSerializer.Serialize(preceding.Select(message => new
                    {
                        role = message.Kind.ToString(),
                        content = message.Content,
                        tool_call_id = message.ToolCallId,
                        tools = message.ToolCalls.Select(call => new { id = call.CallId, name = call.Name, arguments = call.ArgumentsJson })
                    })) + "\n" + CurrentRequestHeader + "\n" + text;
            }
            if (!TextBounds.IsPersistable(text) || Encoding.UTF8.GetByteCount(text) > HarnessProviderLimits.MaxProviderRequestBytes)
                throw new ProviderUnavailableException("Claude native conversation input exceeded its transport bound.");
            var blocks = new List<object>();
            foreach (var message in conversational.Skip(firstNew))
                if (message.Image is { } image)
                {
                    var mcp = JsonSerializer.SerializeToElement(ClaudeCodeProtocol.Image(image));
                    blocks.Add(new { type = "image", source = new { type = "base64", media_type = mcp.GetProperty("mimeType").GetString(), data = mcp.GetProperty("data").GetString() } });
                }
            blocks.AddRange(unseen.Select(message => new { type = "text", text = message.Content }));
            blocks.Add(new { type = "text", text });
            return blocks.ToArray();
        }

        private async Task<JsonElement> ControlAsync(object request, CancellationToken token)
        {
            var id = "harness-" + ++_controlSequence;
            await WriteAsync(new { type = "control_request", request_id = id, request }, token);
            JsonElement result;
            while (!_responses.Remove(id, out result)) await HandleAsync(await NextAsync(token), token);
            return result;
        }

        private async Task HandleAsync(JsonElement frame, CancellationToken token)
        {
            _deadline.Progress();
            var type = ClaudeCodeProtocol.String(frame, "type", 100);
            if (type == "control_response")
            {
                var response = frame.GetProperty("response");
                var id = ClaudeCodeProtocol.String(response, "request_id", 100);
                if (_checkpoint && id == "checkpoint-interrupt")
                {
                    if (!_interruptSent || _interruptAnswered)
                        throw ClaudeCodeProtocol.Failure("an unexpected context interrupt response");
                    _interruptAnswered = true;
                    if (ClaudeCodeProtocol.String(response, "subtype", 100) != "success")
                        throw new ProviderUnavailableException("Claude native context interrupt failed.");
                    return;
                }
                if (_stopGrace is not null && id == StopInterruptId)
                {
                    if (ClaudeCodeProtocol.String(response, "subtype", 100) != "success")
                        throw new ProviderUnavailableException("Claude native interrupt failed.");
                    return;
                }
                if (id != "harness-" + _controlSequence || _responses.ContainsKey(id)) throw ClaudeCodeProtocol.Failure("an unexpected control response");
                if (ClaudeCodeProtocol.String(response, "subtype", 100) != "success")
                    throw new ProviderUnavailableException("Claude native control request failed.");
                _responses[id] = response.TryGetProperty("response", out var value) ? value.Clone() : JsonSerializer.SerializeToElement(new { });
            }
            else if (type == "control_request") await McpAsync(frame, token);
            else if (type == "assistant") await AssistantAsync(frame, token);
            else if (type == "user") await RefusedAsync(frame, token);
            else if (type == "rate_limit_event")
            {
                if (frame.TryGetProperty("rate_limit_info", out var limit) && limit.ValueKind == JsonValueKind.Object
                    && limit.TryGetProperty("status", out var status) && status.ValueKind == JsonValueKind.String && status.ValueEquals("rejected")
                    && limit.TryGetProperty("resetsAt", out var resets) && resets.ValueKind == JsonValueKind.Number
                    && resets.TryGetInt64(out var seconds) && seconds is > 0 and < 253_402_300_800)
                    _limitResets = DateTimeOffset.FromUnixTimeSeconds(seconds);
            }
            else if (type == "stream_event" && _request is { } request)
            {
                var stream = frame.GetProperty("event");
                var eventKind = ClaudeCodeProtocol.String(stream, "type", 100);
                if (request.ToolCallDeltaCallback is { } written) await WrittenCallAsync(stream, eventKind, written);
                if (eventKind == "content_block_start"
                    && stream.TryGetProperty("content_block", out var start))
                {
                    if (_deltaBlock.Length != 0) throw ClaudeCodeProtocol.Failure("a new content block before its predecessor completed");
                    _deltaReasoning = start.GetProperty("type").GetString() == "thinking";
                }
                if (eventKind == "content_block_stop" && _deltaBlock.Length != 0)
                {
                    _streamPending.Add(new(_deltaReasoning, _deltaBlock.ToString()));
                    _deltaBlock.Clear();
                }
                if (eventKind == "content_block_delta")
                {
                    var delta = stream.GetProperty("delta");
                    var kind = ClaudeCodeProtocol.String(delta, "type", 100);
                    if (kind == "text_delta")
                    {
                        var text = DeltaText(delta, "text", ref _contentDeltaBytes, HarnessProviderLimits.MaxAssistantContentBytes);
                        _deltaBlock.Append(text);
                        if (request.ContentDeltaCallback is { } content) await content(text);
                    }
                    else if (kind == "thinking_delta")
                    {
                        var text = DeltaText(delta, "thinking", ref _reasoningDeltaBytes, HarnessProviderLimits.MaxReasoningContentBytes);
                        _deltaBlock.Append(text);
                        if (request.ReasoningDeltaCallback is { } reasoning) await reasoning(text);
                    }
                }
            }
            else if (type == "result") throw new ProviderUnavailableException("Claude native startup did not complete.");
            // Unknown informational event kinds are intentionally ignored, as the
            // pinned SDK requires. Unknown control requests never execute anything.
        }

        // The pieces of a call as the model writes them, for display. The call itself comes with the assistant frame, so a piece
        // that is not as expected is left out and ends nothing.
        private async ValueTask WrittenCallAsync(JsonElement stream, string kind, Func<HarnessToolCallDelta, ValueTask> written)
        {
            if (kind == "message_start")
            {
                // Every call of the response before this one was answered by now, or was given up with it.
                for (; _earlierCalls < _writtenCalls; _earlierCalls++) await written(new(_earlierCalls, null, null, "", Dropped: true));
                _openCall = null;
            }
            else if (kind == "content_block_start")
            {
                if (stream.TryGetProperty("content_block", out var block) && block.TryGetProperty("type", out var type) && type.ValueEquals("tool_use")
                    && block.TryGetProperty("id", out var idValue) && ConfigurationJson.TryReadString(idValue, out var id)
                    && ProviderResultContract.ValidText(id, HarnessProviderLimits.MaxToolCallIdLength)
                    && block.TryGetProperty("name", out var name) && ToolName(name) is var offered && _tools.Any(tool => tool.Name == offered))
                {
                    _openCall = _writtenCalls++;
                    await written(new(_openCall.Value, id, offered, ""));
                }
            }
            else if (kind == "content_block_delta")
            {
                if (_openCall is { } open && stream.TryGetProperty("delta", out var delta) && delta.TryGetProperty("partial_json", out var json)
                    && ConfigurationJson.TryReadString(json, out var text) && text.Length != 0)
                    await written(new(open, null, null, text));
            }
            else if (kind == "content_block_stop") _openCall = null;
            else if (kind == "message_stop" && _openCall is { } broken)
            {
                // The response ended inside the call.
                _openCall = null;
                await written(new(broken, null, null, "", Dropped: true));
            }
        }

        // The failure of a turn that an API error ended, in Claude Code's own words; null for any other failure.
        private ClaudeCodeStreamException? ApiFailure(JsonElement result)
        {
            var status = result.TryGetProperty("api_error_status", out var code) && code.ValueKind == JsonValueKind.Number
                && code.TryGetInt32(out var number) ? number : (int?)null;
            if (status is null && _apiError is null) return null;
            var message = result.TryGetProperty("result", out var text) && ConfigurationJson.TryReadString(text, out var words)
                && !string.IsNullOrWhiteSpace(words) && TextBounds.IsPersistable(words)
                ? "Claude Code: " + TextBounds.Truncate(words.Trim(), MaxApiErrorCharacters)
                : $"Claude Code's request failed ({_apiError ?? $"HTTP {status}"}).";
            var limited = status is 429 or 529 || _apiError is "rate_limit" or "overloaded";
            return new(message, Partial(), limited ? new NativeRateLimitException(message, _limitResets - DateTimeOffset.UtcNow) : null);
        }

        private const int MaxApiErrorCharacters = 500;

        private static string DeltaText(JsonElement value, string name, ref int total, int maximum)
        {
            if (!ConfigurationJson.TryReadString(value.GetProperty(name), out var text)) throw ClaudeCodeProtocol.Failure("invalid native delta");
            var bytes = Encoding.UTF8.GetByteCount(text);
            if (!TextBounds.IsPersistable(text) || bytes > maximum - total) throw ClaudeCodeProtocol.Failure("oversized native deltas");
            total += bytes;
            return text;
        }

        private async Task AssistantAsync(JsonElement frame, CancellationToken token)
        {
            if (_request is not { } request) throw ClaudeCodeProtocol.Failure("assistant output before a user request");
            if (frame.TryGetProperty("parent_tool_use_id", out var parent) && parent.ValueKind != JsonValueKind.Null)
                throw ClaudeCodeProtocol.Failure("unsupported native subagent output");
            var message = frame.GetProperty("message");
            // Claude Code writes an API error as a message of its own, under no model. It is not a reply: the result follows.
            if (ClaudeCodeProtocol.OptionalString(frame, "error", 100) is { } apiError
                && ClaudeCodeProtocol.String(message, "model", ProviderConfig.MaxModelLength) == "<synthetic>")
            {
                _apiError = apiError;
                return;
            }
            if (ClaudeCodeProtocol.String(message, "model", ProviderConfig.MaxModelLength) != _selectedModel)
                throw ClaudeCodeProtocol.Failure("an unexpected model switch");
            var outputId = ClaudeCodeProtocol.String(frame, "uuid", 100);
            if (!_seenOutput.Add(outputId)) throw ClaudeCodeProtocol.Failure("duplicate assistant output");
            // Claude reports each block of a response in a frame of its own; the message ID is the response's.
            var step = message.TryGetProperty("id", out var messageId) && ConfigurationJson.TryReadString(messageId, out var response)
                && response.Length is > 0 and <= HarnessProviderLimits.MaxToolCallIdLength && TextBounds.IsPersistable(response) ? response : null;
            var blocks = message.GetProperty("content");
            if (blocks.ValueKind != JsonValueKind.Array) throw ClaudeCodeProtocol.Failure("invalid assistant blocks");
            foreach (var block in blocks.EnumerateArray())
            {
                var kind = ClaudeCodeProtocol.String(block, "type", 100);
                if (kind is "text" or "thinking")
                {
                    if (!ConfigurationJson.TryReadString(block.GetProperty(kind == "text" ? "text" : "thinking"), out var text))
                        throw ClaudeCodeProtocol.Failure("invalid native assistant text");
                    // Thinking whose text the API omits arrives as a block that only carries its signature.
                    if (text.Length == 0) continue;
                    ClaudeCodeProtocol.Append(kind == "text" ? _content : _reasoning, text,
                        ref (kind == "text" ? ref _contentBytes : ref _reasoningBytes),
                        kind == "text" ? HarnessProviderLimits.MaxAssistantContentBytes : HarnessProviderLimits.MaxReasoningContentBytes);
                    if (_streamPending.Count != 0)
                    {
                        var streamed = _streamPending[0];
                        if (streamed.Reasoning != (kind == "thinking") || streamed.Content != text)
                            throw ClaudeCodeProtocol.Failure("contradictory streamed assistant content");
                        _streamPending.RemoveAt(0);
                    }
                    else if (_deltaBlock.Length != 0)
                    {
                        if (_deltaReasoning != (kind == "thinking") || _deltaBlock.ToString() != text)
                            throw ClaudeCodeProtocol.Failure("contradictory streamed assistant content");
                        _deltaBlock.Clear();
                    }
                    var item = new HarnessOutputItem(kind == "thinking", text);
                    _ordered.Add(item);
                    if (request.OutputCompletedCallback is { } completed)
                    {
                        // Blank output is not a message: as at a turn's end and before a tool call, it is not saved.
                        if (!string.IsNullOrWhiteSpace(text)) await completed([item], token);
                        _ordered.RemoveAt(_ordered.Count - 1);
                    }
                }
                else if (kind == "tool_use")
                {
                    var id = ClaudeCodeProtocol.String(block, "id", HarnessProviderLimits.MaxToolCallIdLength);
                    var name = ToolName(block.GetProperty("name"));
                    var args = block.GetProperty("input").GetRawText();
                    var bytes = Encoding.UTF8.GetByteCount(args);
                    if (!_pendingCalls.TryAdd(id, (bytes > HarnessProviderLimits.MaxToolArgumentsBytes
                        ? new(id, name, HarnessToolCall.OversizedArgumentsPlaceholder(bytes)) { OversizedArgumentBytes = bytes }
                        : new(id, name, args), step))) throw ClaudeCodeProtocol.Failure("two open calls with one native tool ID");
                    if (request.ToolCallStartedCallback is { } started) await started(new(id, name));
                }
                else if (kind != "redacted_thinking") throw ClaudeCodeProtocol.Failure("unsupported native assistant content");
            }
        }

        // The model can write any name. Claude Code itself refuses one that was not offered (RefusedAsync), so such a name is only recorded.
        private static string ToolName(JsonElement value)
        {
            if (!ConfigurationJson.TryReadString(value, out var name)) throw ClaudeCodeProtocol.Failure("invalid native tool name");
            if (name.StartsWith(ClaudeCodeProtocol.ToolPrefix, StringComparison.Ordinal)) name = name[ClaudeCodeProtocol.ToolPrefix.Length..];
            return ProviderResultContract.ValidText(name, HarnessProviderLimits.MaxToolNameLength) ? name : HarnessToolCall.Unnamed;
        }

        // Claude Code answered calls itself: a name it does not know, or arguments that are not JSON. The model reads its answer and
        // goes on, so the call is recorded with that answer, like any other call that could not run.
        private async Task RefusedAsync(JsonElement frame, CancellationToken token)
        {
            if (_request?.OrderedToolCallback is not { } record || !frame.TryGetProperty("message", out var message)
                || !message.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array) return;
            foreach (var block in content.EnumerateArray())
            {
                if (block.ValueKind != JsonValueKind.Object || !block.TryGetProperty("tool_use_id", out var reference)
                    || !ConfigurationJson.TryReadString(reference, out var id) || !block.TryGetProperty("content", out var answer)
                    || !ConfigurationJson.TryReadString(answer, out var text) || !_pendingCalls.Remove(id, out var refused)) continue;
                // A checkpoint or a Stop ends the turn; its open calls get their results from Core.
                if (_checkpoint || _stopGrace is not null) continue;
                var words = text.Replace("<tool_use_error>", "", StringComparison.Ordinal).Replace("</tool_use_error>", "", StringComparison.Ordinal).Trim();
                _deadline.Pause();
                try
                {
                    await record(new(refused.Call with
                    {
                        Refusal = words.Length == 0 ? "Claude Code refused this call." : TextBounds.Truncate(words, ExecTool.MaxErrorLength).TrimEnd()
                    }, _ordered.ToArray(), refused.Step), token);
                    _ordered.Clear();
                }
                finally { _deadline.Resume(); }
                _answeredCalls++;
            }
        }

        private async Task McpAsync(JsonElement frame, CancellationToken token)
        {
            var id = ClaudeCodeProtocol.String(frame, "request_id", 100);
            var request = frame.GetProperty("request");
            if (ClaudeCodeProtocol.String(request, "subtype", 100) != "mcp_message"
                || ClaudeCodeProtocol.String(request, "server_name", 100) != ClaudeCodeProtocol.ServerName)
            {
                await WriteAsync(new { type = "control_response", response = new { subtype = "error", request_id = id, error = "Unsupported Harness native control request." } }, token);
                return;
            }
            var message = request.GetProperty("message");
            var method = ClaudeCodeProtocol.String(message, "method", 100);
            object result;
            if (method == "initialize")
                result = new
                {
                    protocolVersion = ClaudeCodeProtocol.String(message.GetProperty("params"), "protocolVersion", 100),
                    capabilities = new { tools = new { listChanged = false } },
                    serverInfo = new { name = "Harness", version = "1" }
                };
            else if (method == "tools/list")
                result = new { tools = _tools.Select(tool => new { name = tool.Name, description = tool.Description, inputSchema = tool.InputSchema }) };
            else if (method == "ping") result = new { };
            else if (method.StartsWith("notifications/", StringComparison.Ordinal)) result = new { };
            else if (method == "tools/call")
            {
                if (_stopGrace is not null) return; // The interrupt ends it unanswered.
                if (_request is not { } run || _checkpoint) throw ClaudeCodeProtocol.Failure("tool execution outside an active turn");
                var parameters = message.GetProperty("params");
                var name = ClaudeCodeProtocol.String(parameters, "name", HarnessProviderLimits.MaxToolNameLength);
                var nativeId = ClaudeCodeProtocol.String(parameters.GetProperty("_meta"), "claudecode/toolUseId", HarnessProviderLimits.MaxToolCallIdLength);
                if (!_pendingCalls.Remove(nativeId, out var pending) || name != pending.Call.Name)
                    throw ClaudeCodeProtocol.Failure("a mismatched native tool callback");
                var call = pending.Call;
                var args = parameters.GetProperty("arguments");
                if (call.OversizedArgumentBytes is null)
                {
                    using var expected = JsonDocument.Parse(call.ArgumentsJson);
                    // Arguments that are no object arrive here as one. Core answers what the model wrote.
                    if (expected.RootElement.ValueKind == JsonValueKind.Object && !JsonElement.DeepEquals(expected.RootElement, args))
                        throw ClaudeCodeProtocol.Failure("changed native tool arguments");
                }
                var toolToken = _toolTokens.TryGetValue(id, out var owned) ? owned.Signal.Token : token;
                HarnessToolResult output;
                _deadline.Pause();
                try
                {
                    output = await run.OrderedToolCallback!(new(call, _ordered.ToArray(), pending.Step), toolToken);
                    _ordered.Clear();
                }
                finally
                {
                    _deadline.Resume();
                    if (_toolTokens.TryRemove(id, out var source))
                    { _mcpTokens.TryRemove(source.McpId, out _); source.Signal.Dispose(); }
                }
                if (output is null || !TextBounds.IsPersistable(output.Content)
                    || Encoding.UTF8.GetByteCount(output.Content) > HarnessProviderLimits.MaxProviderRequestBytes
                    || output.Video is not null || output.Audio is not null)
                    throw ClaudeCodeProtocol.Failure("invalid native tool output");
                var content = new List<object> { new { type = "text", text = output.Content } };
                if (output.Image is { } image) content.Add(ClaudeCodeProtocol.Image(image));
                result = new { content, isError = !output.Success };
                _checkpoint |= output.ContextCheckpointRequested;
            }
            else throw ClaudeCodeProtocol.Failure("an unsupported native MCP method");
            object rpc = message.TryGetProperty("id", out var rpcId)
                ? new { jsonrpc = "2.0", id = rpcId, result } : new { };
            if (_checkpoint && !_interruptSent)
            {
                _interruptSent = true;
                await WriteAsync(new { type = "control_request", request_id = "checkpoint-interrupt", request = new { subtype = "interrupt" } }, token);
            }
            await WriteAsync(new
            {
                type = "control_response",
                response = new
                {
                    subtype = "success",
                    request_id = id,
                    response = new { mcp_response = rpc }
                }
            }, token);
            if (method == "tools/call") _answeredCalls++;
        }

        private async Task WriteAsync(object value, CancellationToken token)
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(value);
            if (bytes.Length > ClaudeCodeProtocol.MaxFrameBytes) throw ClaudeCodeProtocol.Failure("an oversized native request");
            await _writer.WaitAsync(token);
            try
            {
                await _process.StandardInput.BaseStream.WriteAsync(bytes, token);
                await _process.StandardInput.BaseStream.WriteAsync("\n"u8.ToArray(), token);
                await _process.StandardInput.BaseStream.FlushAsync(token);
            }
            finally { _writer.Release(); }
        }

        private async Task<JsonElement> NextAsync(CancellationToken token)
        {
            try { return await _messages.Reader.ReadAsync(token); }
            catch (ChannelClosedException error) { throw new ProviderUnavailableException("Claude native output ended before completion.", error.InnerException ?? error); }
        }

        private async Task ReadAsync()
        {
            Exception? failure = null;
            try
            {
                var output = _stdoutStream = (_stdoutReader = _process.StandardOutput).BaseStream;
                var buffer = new byte[8192];
                using var line = new MemoryStream();
                var total = 0;
                while (true)
                {
                    // Logical cancellation stops native work, not ownership of
                    // its pipes. Only a zero-byte read establishes physical EOF.
                    var count = await output.ReadAsync(buffer);
                    if (count == 0) { _stdoutEof = true; break; }
                    for (var offset = 0; offset < count;)
                    {
                        var newline = Array.IndexOf(buffer, (byte)'\n', offset, count - offset);
                        var end = newline < 0 ? count : newline;
                        if (end - offset > ClaudeCodeProtocol.MaxFrameBytes - line.Length) throw ClaudeCodeProtocol.Failure("an oversized native frame");
                        line.Write(buffer, offset, end - offset);
                        if (newline >= 0)
                        {
                            var frameBytes = checked((int)line.Length);
                            // --verbose echoes every tool result back as a `user` frame (an image
                            // result is tens of MiB). Harness never consumes those echoes, so they
                            // are validated without a document or a copy, not retained, and not
                            // charged to the stream bound, which covers only frames handed to the
                            // turn (and so bounds what the channel holds). Only its own refusal of a call is read.
                            if (ClaudeCodeProtocol.IsUserEcho(line.GetBuffer().AsSpan(0, frameBytes))
                                && !ClaudeCodeProtocol.IsRefusal(line.GetBuffer().AsSpan(0, frameBytes)))
                            {
                                line.SetLength(0);
                                offset = newline + 1;
                                continue;
                            }
                            using var document = JsonDocument.Parse(line.GetBuffer().AsMemory(0, frameBytes), ClaudeCodeProtocol.FrameOptions);
                            var value = document.RootElement.Clone();
                            line.SetLength(0);
                            if (value.ValueKind != JsonValueKind.Object) throw ClaudeCodeProtocol.Failure("a nonobject native frame");
                            var type = ClaudeCodeProtocol.String(value, "type", 100);
                            if (type == "control_cancel_request")
                            {
                                var id = ClaudeCodeProtocol.String(value, "request_id", 100);
                                if (_toolTokens.TryGetValue(id, out var source)) Cancel(source.Signal);
                            }
                            else
                            {
                                var handled = false;
                                if (type == "control_request" && value.TryGetProperty("request", out var request)
                                    && request.TryGetProperty("message", out var message)
                                    && request.TryGetProperty("subtype", out var subtype) && subtype.GetString() == "mcp_message"
                                    && request.TryGetProperty("server_name", out var server) && server.GetString() == ClaudeCodeProtocol.ServerName)
                                {
                                    var id = ClaudeCodeProtocol.String(value, "request_id", 100);
                                    var method = ClaudeCodeProtocol.String(message, "method", 100);
                                    var identity = ClaudeCodeProtocol.McpRequestIdentity(message, method);
                                    if (identity is not null && !_seenMcpRequests.Add(identity)) throw ClaudeCodeProtocol.Failure("a reused MCP request identity");
                                    if (method == "tools/call")
                                    {
                                        var source = new OwnedCancellationSignal(_lifetime.Token);
                                        var control = new ToolControl(id, identity!, source);
                                        if (!_toolTokens.TryAdd(id, control) || !_mcpTokens.TryAdd(identity!, control))
                                        { source.Dispose(); throw ClaudeCodeProtocol.Failure("a duplicate control request"); }
                                    }
                                    else if (method == "notifications/cancelled")
                                    {
                                        try
                                        {
                                            var cancelled = ClaudeCodeProtocol.McpIdentity(message.GetProperty("params").GetProperty("requestId"));
                                            if (_mcpTokens.TryGetValue(cancelled, out var control)) Cancel(control.Signal);
                                        }
                                        catch (Exception invalid) when (invalid is ProviderProtocolException or KeyNotFoundException or InvalidOperationException)
                                        { /* MCP cancellation is fire-and-forget; malformed/retired targets are expected no-ops. */ }
                                    }
                                    if (method == "ping")
                                    {
                                        await WriteAsync(new
                                        {
                                            type = "control_response",
                                            response = new
                                            {
                                                subtype = "success",
                                                request_id = id,
                                                response = new { mcp_response = new { jsonrpc = "2.0", id = message.GetProperty("id"), result = new { } } }
                                            }
                                        }, _lifetime.Token);
                                        handled = true;
                                    }
                                }
                                if (!handled)
                                {
                                    if (frameBytes > HarnessProviderLimits.MaxProviderStreamBytes - total)
                                        throw ClaudeCodeProtocol.Failure("an oversized native stream");
                                    total += frameBytes;
                                    await _messages.Writer.WriteAsync(value);
                                }
                            }
                        }
                        offset = newline < 0 ? count : newline + 1;
                    }
                }
                if (line.Length != 0) throw ClaudeCodeProtocol.Failure("a truncated native frame");
            }
            catch (Exception error)
            {
                failure = error;
                RecordReaderFailure(error);
                _messages.Writer.TryComplete(error);
                Kill();
                // Stop interpreting a failed protocol, but retain the actual
                // pipe consumer until EOF. A descendant can keep a parent's
                // redirected handle open after the parent has exited.
                if (_stdoutStream is not { } output) throw;
                var discard = new byte[8192];
                while (await output.ReadAsync(discard) != 0) { }
                _stdoutEof = true;
            }
            finally { _messages.Writer.TryComplete(failure); }
        }

        private void Cancel(OwnedCancellationSignal signal) =>
            _cancellations.GetOrAdd(signal, static owned => Task.Run(owned.Cancel));

        private async Task DrainErrorAsync()
        {
            // Drain without accumulating raw diagnostics which can contain user
            // prompts/auth URLs. Pipe failure is an owned operation failure.
            var buffer = new byte[4096];
            try
            {
                var error = _stderrStream = (_stderrReader = _process.StandardError).BaseStream;
                while (await error.ReadAsync(buffer) != 0) { }
                _stderrEof = true;
            }
            catch (Exception error) { RecordReaderFailure(error); _messages.Writer.TryComplete(error); Kill(); }
        }

        private void RecordReaderFailure(Exception failure) => Interlocked.CompareExchange(ref _readerFailure, failure, null);

        private void Kill()
        {
            try { if (!_process.HasExited) _ = NativeProcessSignals.KillTree(_process); }
            catch (InvalidOperationException) when (_process.HasExited) { }
        }

        public async ValueTask DisposeAsync()
        {
            if (!_started)
            {
                if (_startAttempted)
                    throw new ClaudeCodeCleanupException(new ProviderUnavailableException("Claude native startup ownership could not be established."));
                _writer.Dispose(); _lifetime.Dispose(); _process.Dispose();
                return;
            }
            Exception? failure = null;
            var settled = false;
            var exitCode = 0;
            try
            {
                var drain = _trailingDrain ??= DrainTrailingAsync();
                try { _process.StandardInput.Close(); }
                catch (Exception closeFailure) { RecordReaderFailure(closeFailure); Kill(); }
                using var grace = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                try { await _process.WaitForExitAsync(grace.Token); }
                catch (OperationCanceledException) { Kill(); }
                using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await _process.WaitForExitAsync(cleanup.Token);
                await Task.WhenAll(_read, _stderr, drain).WaitAsync(cleanup.Token);
                if (!_cancellations.IsEmpty) await Task.WhenAll(_cancellations.Values).WaitAsync(cleanup.Token);
                if (!_stdoutEof || !_stderrEof) throw new IOException("Claude native pipe closure was not established.");
                exitCode = _process.ExitCode;
                settled = true;
            }
            catch (Exception error)
            {
                failure = error;
                try { Kill(); }
                catch (Exception killFailure) { failure = new AggregateException(error, killFailure); }
            }
            finally
            {
                _killOnCancellation.Dispose();
                _stopGrace?.Dispose();
                if (settled)
                {
                    // Process.Dispose leaves externally acquired redirected
                    // streams open. Close both wrappers and retained bases only
                    // after every consumer has settled; a failed close remains
                    // owned for cleanup retry, with all close failures reported.
                    var closeFailures = new List<Exception>();
                    CloseOwned(ref _stdoutReader, closeFailures);
                    CloseOwned(ref _stdoutStream, closeFailures);
                    CloseOwned(ref _stderrReader, closeFailures);
                    CloseOwned(ref _stderrStream, closeFailures);
                    if (closeFailures.Count != 0)
                        failure = failure is null ? new AggregateException(closeFailures)
                            : new AggregateException([failure, .. closeFailures]);
                    else
                    {
                        foreach (var source in _toolTokens.Values) source.Signal.Dispose();
                        _writer.Dispose(); _lifetime.Dispose(); _process.Dispose();
                    }
                }
            }
            if (failure is not null) throw new ClaudeCodeCleanupException(failure);
            if (_terminalSuccess && (exitCode != 0 || _readerFailure is not (null or OperationCanceledException)))
                throw new ClaudeCodeStreamException("Claude native process failed after its terminal result.", Partial(), _readerFailure);
        }

        private static void CloseOwned<T>(ref T? resource, List<Exception> failures) where T : class, IDisposable
        {
            if (resource is null) return;
            try { resource.Dispose(); resource = null; }
            catch (Exception failure) { failures.Add(failure); }
        }

        private async Task DrainTrailingAsync()
        {
            try
            {
                await foreach (var trailing in _messages.Reader.ReadAllAsync())
                    if (_terminalSuccess && trailing.GetProperty("type").GetString() is "assistant" or "result" or "control_request")
                    {
                        RecordReaderFailure(ClaudeCodeProtocol.Failure("native work after completion"));
                        Kill();
                    }
            }
            catch (Exception failure) { RecordReaderFailure(failure); }
        }
    }
}

internal sealed class ClaudeCodeCleanupException(Exception inner)
    : ProviderUnavailableException("Claude native process cleanup did not settle.", inner);

internal sealed class ClaudeCodeStreamException(string message, HarnessPartialTurn partial, Exception? inner = null)
    : ProviderUnavailableException(message, inner), IHarnessProviderStreamFailure
{
    public HarnessPartialTurn PartialTurn => partial;
}

internal sealed class ClaudeCodeStreamCancellation(string message, HarnessPartialTurn partial, Exception inner, CancellationToken token)
    : OperationCanceledException(message, inner, token), IHarnessProviderStreamFailure, IHarnessProviderStreamCancellation
{
    public HarnessPartialTurn PartialTurn => partial;
}
