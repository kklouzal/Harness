using System.Threading.Channels;

/// <summary>What the worker's two adapters expose for one account, which the bridge calls for sign-in and status.</summary>
internal interface INativeAccountOperations
{
    Task<ProviderAuthenticationStatus> GetAuthenticationStatusAsync(CancellationToken cancellationToken);
    Task<ProviderAuthenticationChallenge> StartAuthenticationAsync(CancellationToken cancellationToken);
    Task<ProviderAuthenticationCompletion> PollAuthenticationAsync(string loginId, TimeSpan wait, CancellationToken cancellationToken);
    Task<ProviderAuthenticationCompletion> CancelAuthenticationAsync(string loginId, CancellationToken cancellationToken);
    Task<ProviderAuthenticationCompletion> SubmitAuthenticationCodeAsync(string loginId, string authorizationCode, CancellationToken cancellationToken) =>
        throw new UnsupportedProviderCapabilityException("authentication", "Browser authorization code submission");
}

/// <summary>
/// Removes a native home's account state: everything the CLI owns, without reading any of it. Only Harness's own journal and the
/// empty managed directory stay. No vendor logout: it would need the network and a pinned-binary contract, and erasing must work
/// without either. Tokens already issued stay valid at the vendor until they expire or the owner revokes them there.
/// </summary>
internal static class NativeHomeErasure
{
    internal const string JournalDirectory = ".harness";
    internal const string ManagedDirectory = "work";

    internal static void Erase(string home)
    {
        foreach (var entry in new DirectoryInfo(home).EnumerateFileSystemInfos())
        {
            if (entry.Name is JournalDirectory or ManagedDirectory) continue;
            // A link is removed as a link, whatever it points at. Recursive deletion does not follow one either.
            if (entry is DirectoryInfo directory && directory.LinkTarget is null) directory.Delete(recursive: true);
            else entry.Delete();
        }
        LinuxDirectoryDurability.Synchronize(home, "Native home");
    }
}

/// <summary>A worker's adapters and what it knows of their state. One instance per process; a process serves one owner.</summary>
internal sealed class NativeWorkerOperations(
    Guid owner,
    string codexManagedDirectory,
    string claudeManagedDirectory,
    CodexProviderAdapter codex,
    ClaudeCodeProviderAdapter claude,
    ICodexAuthenticationScopeStore codexScope,
    ClaudeCodeAccountAdmission claudeAdmission,
    Func<CancellationToken, Task<CodexAuthenticationDiagnosticResult>>? diagnose = null,
    Func<(int PendingLogins, int CredentialWriters, bool Quarantined)>? accounts = null,
    Func<CancellationToken, Task<bool>>? retireIdleHosts = null,
    string role = OwnerPodTemplate.RoleOwner)
{
    internal Guid Owner { get; } = owner;
    internal NativeOperationRegistry Operations { get; } = new();
    // Logins this process started, so a restarted server can end the ones it can no longer follow up.
    private readonly List<(string Kind, string LoginId)> _logins = [];

    private (IProviderTurnExecutor Executor, IProviderNativeContinuationCapability Continuation, IProviderModelCatalogCapability Catalog,
        INativeAccountOperations Account, string ManagedDirectory) For(string? kind) => kind switch
        {
            ProviderTypes.Codex => (codex, codex, codex, codex, codexManagedDirectory),
            ProviderTypes.ClaudeCode => (claude, claude, claude, claude, claudeManagedDirectory),
            _ => throw new UnsupportedProviderCapabilityException(kind ?? "native", "Native provider kind")
        };

    private void RequireSnapshot(string kind, NativeProviderSnapshot snapshot, string? revision)
    {
        if (snapshot.Type != kind)
            throw new ArgumentException("The provider snapshot does not match the operation's kind.");
        if (revision is null || revision != snapshot.Revision)
            throw new ArgumentException("The provider snapshot does not match the operation's configuration revision.");
    }

    internal async Task<NativeAuthScope> ReadAuthScopeAsync(string kind, CancellationToken cancellationToken)
    {
        if (kind == ProviderTypes.ClaudeCode)
        {
            var known = claudeAdmission.KnownGeneration;
            return new(known, known is null);
        }
        For(kind);
        try
        {
            await using var use = await codexScope.AcquireUseAsync(cancellationToken);
            return new(use.Generation, false);
        }
        catch (CodexAppServerProtocolException) { return new(null, true); }
    }

    internal async Task<NativeAuthStatusReply> ReadAuthenticationAsync(string kind, CancellationToken cancellationToken)
    {
        if (kind == ProviderTypes.Codex)
        {
            // An unresolved journal still permits account inspection. A resolved
            // generation must remain owned through the observation it identifies.
            CodexAuthenticationUseLease? use = null;
            try { use = await codexScope.AcquireUseAsync(cancellationToken); }
            catch (CodexAppServerProtocolException) { }
            await using var lease = use;
            var account = await codex.GetAuthenticationStatusAsync(cancellationToken);
            return new(account.Authenticated, account.AccountType, account.DisplayIdentifier, account.PlanType,
                lease?.Generation, lease is null);
        }
        var status = await For(kind).Account.GetAuthenticationStatusAsync(cancellationToken);
        var scope = await ReadAuthScopeAsync(kind, cancellationToken);
        return new(status.Authenticated, status.AccountType, status.DisplayIdentifier, status.PlanType, scope.Generation, scope.Unresolved);
    }

    internal async Task<NativeLoginStart> StartLoginAsync(string kind, CancellationToken cancellationToken)
    {
        // While pending, `claude auth login` listens on loopback, which a Pod's containers share: it runs only where no agent command does (OD9, spec 13.1).
        if (kind == ProviderTypes.ClaudeCode && role != OwnerPodTemplate.RoleSignIn)
            throw new UnsupportedProviderCapabilityException(kind, "Claude sign-in outside its own Pod");
        var challenge = await For(kind).Account.StartAuthenticationAsync(cancellationToken);
        lock (_logins)
        {
            // Each kind allows one active login, so the oldest here have long settled.
            _logins.Add((kind, challenge.LoginId));
            if (_logins.Count > 128) _logins.RemoveAt(0);
        }
        return new(challenge.LoginId, challenge.VerificationUrl, challenge.UserCode, challenge.ExpiresAt, challenge.FlowKind);
    }

    internal async Task<NativeLoginCompletion> PollLoginAsync(string kind, string loginId, TimeSpan wait, CancellationToken cancellationToken)
    {
        var completion = await For(kind).Account.PollAuthenticationAsync(loginId, wait, cancellationToken);
        return new(completion.State, completion.ExpiresAt);
    }

    internal async Task<NativeLoginCompletion> CancelLoginAsync(string kind, string loginId, CancellationToken cancellationToken)
    {
        var completion = await For(kind).Account.CancelAuthenticationAsync(loginId, cancellationToken);
        return new(completion.State, completion.ExpiresAt);
    }

    internal async Task<NativeLoginCompletion> SubmitLoginCodeAsync(string kind, string loginId, string code, CancellationToken cancellationToken)
    {
        var completion = await For(kind).Account.SubmitAuthenticationCodeAsync(loginId, code, cancellationToken);
        return new(completion.State, completion.ExpiresAt);
    }

    /// <summary>A restarted server lost every login's binding, so none can ever be followed up: end them rather than pin the Pod until expiry.</summary>
    internal async Task AbandonLoginsAsync(CancellationToken cancellationToken)
    {
        (string Kind, string LoginId)[] known;
        lock (_logins) { known = _logins.ToArray(); _logins.Clear(); }
        foreach (var (kind, loginId) in known)
        {
            try { await For(kind).Account.CancelAuthenticationAsync(loginId, cancellationToken); }
            catch (Exception exception) when (exception is ProviderAuthenticationSessionNotFoundException or ProviderUnavailableException or ProviderProtocolException)
            {
                // It already settled and was retired, or its own 15-minute expiry still ends it: it cannot block the reconnect.
            }
        }
    }

    internal async Task<NativeAuthScope> FenceExternalSignInAsync(string kind, CancellationToken cancellationToken)
    {
        RequireClaudeInOwnerPod(kind);
        var before = await claude.FenceExternalSignInAsync(cancellationToken);
        return new(before, before is null);
    }

    internal async Task<NativeAuthScope> ReleaseExternalSignInFenceAsync(string kind, long generation, CancellationToken cancellationToken)
    {
        RequireClaudeInOwnerPod(kind);
        claude.ReleaseExternalSignInFence(generation);
        return await ReadAuthScopeAsync(kind, cancellationToken);
    }

    private void RequireClaudeInOwnerPod(string kind)
    {
        if (kind != ProviderTypes.ClaudeCode || role != OwnerPodTemplate.RoleOwner)
            throw new UnsupportedProviderCapabilityException(kind, "A sign-in fence");
    }

    internal async Task<NativeAuthScope> EraseAccountAsync(string kind, CancellationToken cancellationToken)
    {
        if (kind == ProviderTypes.Codex)
            return new(await codex.EraseAccountAsync(cancellationToken), false);
        For(kind);
        await claude.EraseAccountAsync(cancellationToken);
        return await ReadAuthScopeAsync(kind, cancellationToken);
    }

    internal Task<CodexAuthenticationDiagnosticResult> DiagnoseAsync(CancellationToken cancellationToken) =>
        diagnose?.Invoke(cancellationToken)
        ?? throw new UnsupportedProviderCapabilityException(ProviderTypes.Codex, "Authentication diagnostics");

    internal async Task<string> ReadContinuationScopeAsync(string kind, NativeProviderSnapshot snapshot, string? revision, CancellationToken cancellationToken)
    {
        RequireSnapshot(kind, snapshot, revision);
        return await For(kind).Continuation.GetContinuationScopeAsync(snapshot.ToProvider(Owner), cancellationToken);
    }

    internal async Task<NativeCatalogReply> ListModelsAsync(string kind, NativeProviderSnapshot snapshot, string? revision, CancellationToken cancellationToken)
    {
        RequireSnapshot(kind, snapshot, revision);
        if (kind == ProviderTypes.Codex)
        {
            // One credential use covers every page, including the generation in
            // the result. Individual app-server calls have their own host leases.
            await using var use = await codexScope.AcquireUseAsync(cancellationToken);
            var catalog = await codex.ListModelsAsync(snapshot.ToProvider(Owner), cancellationToken);
            return new(catalog, use.Generation);
        }
        var models = await For(kind).Catalog.ListModelsAsync(snapshot.ToProvider(Owner), cancellationToken);
        var scope = await ReadAuthScopeAsync(kind, cancellationToken);
        return new(models, scope.Generation);
    }

    internal async Task<HarnessProviderModelSupport> ReadModelSupportAsync(string kind, NativeProviderSnapshot snapshot, string? revision, CancellationToken cancellationToken)
    {
        RequireSnapshot(kind, snapshot, revision);
        if (kind == ProviderTypes.Codex)
        {
            await using var use = await codexScope.AcquireUseAsync(cancellationToken);
            return await codex.GetModelSupportAsync(snapshot.ToProvider(Owner), cancellationToken);
        }
        return await For(kind).Executor.GetModelSupportAsync(snapshot.ToProvider(Owner), cancellationToken);
    }

    internal NativeWorkerState ReadState()
    {
        var (pending, writers, quarantined) = accounts?.Invoke() ?? (0, 0, false);
        return new(Operations.Active, pending, writers, quarantined || claudeAdmission.IsQuarantined);
    }

    /// <summary>Drain step 4: closes an idle app-server. False means a lease still holds it.</summary>
    internal async Task<NativeSettlement> RetireIdleHostsAsync(CancellationToken cancellationToken)
    {
        var retired = retireIdleHosts is null || await retireIdleHosts(cancellationToken);
        var state = ReadState();
        return new(retired && !state.HasLiveWork, state.HasLiveWork);
    }

    /// <summary>Runs one admitted turn to its terminal frame. The caller already checked its envelope.</summary>
    internal async Task RunTurnAsync(NativeTurnSession session, string kind, NativeTurnStart start, string? revision, long? authGeneration)
    {
        Exception? failure = null;
        HarnessTurnResult? result = null;
        try
        {
            RequireSnapshot(kind, start.Provider, revision);
            // The server read this moments ago under its lease. A change since then is a sign-in it did not account for.
            var scope = await ReadAuthScopeAsync(kind, session.Cancellation);
            if (scope.Generation != authGeneration)
                throw new ProviderUnavailableException("The native account changed before this turn was admitted; retry with the current account.");
            var target = For(kind);
            result = await target.Executor.ExecuteTurnAsync(start.Provider.ToProvider(Owner), session.BuildRequest(start, target.ManagedDirectory), session.Cancellation);
        }
        catch (Exception exception) { failure = exception; }
        await session.CompleteAsync(result, failure);
    }
}

/// <summary>The worker's record of in-flight operations, which pins its Pod and answers settlement questions.</summary>
internal sealed class NativeOperationRegistry
{
    private readonly object _gate = new();
    private readonly Dictionary<Guid, TaskCompletionSource> _active = [];
    private readonly HashSet<Guid> _settled = [];
    private readonly Queue<Guid> _settledOrder = new();
    private int _reads;

    internal int Active { get { lock (_gate) return _active.Count + _reads; } }

    /// <summary>False for a reused identity, null for capacity: neither runs.</summary>
    internal bool? TryBegin(Guid operation)
    {
        lock (_gate)
        {
            if (_active.ContainsKey(operation) || _settled.Contains(operation)) return false;
            if (_active.Count >= NativeBridgeLimits.MaxConcurrentTurns) return null;
            _active.Add(operation, new(TaskCreationOptions.RunContinuationsAsynchronously));
            return true;
        }
    }

    internal void Finish(Guid operation)
    {
        lock (_gate)
        {
            if (!_active.Remove(operation, out var done)) return;
            done.TrySetResult();
            _settled.Add(operation);
            _settledOrder.Enqueue(operation);
            if (_settledOrder.Count > NativeBridgeLimits.MaxSettledOperations) _settled.Remove(_settledOrder.Dequeue());
        }
    }

    internal IDisposable BeginRead()
    {
        lock (_gate) _reads++;
        return new ReadScope(this);
    }

    private sealed class ReadScope(NativeOperationRegistry owner) : IDisposable
    {
        private int _released;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) != 0) return;
            lock (owner._gate) owner._reads--;
        }
    }

    internal async Task<NativeSettlement> SettleAsync(Guid operation, TimeSpan wait, CancellationToken cancellationToken)
    {
        Task? running;
        lock (_gate) running = _active.TryGetValue(operation, out var done) ? done.Task : null;
        if (running is not null)
        {
            try { await running.WaitAsync(wait, cancellationToken); }
            catch (TimeoutException) { return new(false, true); }
        }
        return new(true, false);
    }
}

/// <summary>
/// One turn's side of the stream. It writes frames in order under back-pressure, and turns the server's replies into
/// the same callbacks the adapter would have called in-process, so the runtime's deadlines pause exactly as they do there.
/// </summary>
internal sealed class NativeTurnSession : IAsyncDisposable
{
    private readonly Stream _output;
    private readonly CancellationTokenSource _cancel;
    private readonly CancellationToken _abort;
    private readonly SemaphoreSlim _writer = new(1, 1);
    private readonly Dictionary<long, TaskCompletionSource<NativeTurnReply>> _waiting = [];
    private readonly Channel<RunSteeringInstruction> _steering = Channel.CreateBounded<RunSteeringInstruction>(
        new BoundedChannelOptions(32) { SingleWriter = true, FullMode = BoundedChannelFullMode.Wait });
    private readonly CancellationTokenSource _heartbeatStop = new();
    private readonly Task _heartbeat;
    private readonly TimeSpan _heartbeatInterval;
    private readonly List<Task> _steeringOutcomes = [];
    private readonly bool _steps;
    private readonly bool _kept;
    private readonly bool _arguments;
    private HarnessTurnUsage? _pendingUsage;
    private long _sequence;
    private int _dead;

    internal NativeTurnSession(Stream output, CancellationToken aborted, TimeSpan? heartbeat = null, bool steps = false, bool kept = false,
        bool arguments = false)
    {
        _output = output;
        _steps = steps;
        _kept = kept;
        _arguments = arguments;
        _abort = aborted;
        _cancel = CancellationTokenSource.CreateLinkedTokenSource(aborted);
        _heartbeatInterval = heartbeat ?? NativeBridgeLimits.Heartbeat;
        _heartbeat = BeatAsync();
    }

    internal CancellationToken Cancellation => _cancel.Token;
    internal void Cancel()
    {
        try { _cancel.Cancel(); }
        catch (ObjectDisposedException) { /* The turn already finished. */ }
    }

    private async Task BeatAsync()
    {
        try
        {
            while (true)
            {
                await Task.Delay(_heartbeatInterval, _heartbeatStop.Token);
                // A blocked writer means the server is not reading; it is not waiting on silence then either.
                if (!await _writer.WaitAsync(0)) continue;
                try { await WriteLockedAsync(sequence => new(sequence, NativeFrameTypes.Heartbeat)); }
                finally { _writer.Release(); }
            }
        }
        catch (OperationCanceledException) { }
        catch (IOException) { }
        catch (ObjectDisposedException) { }
    }

    private async Task<long> WriteLockedAsync(Func<long, NativeFrame> build, TaskCompletionSource<NativeTurnReply>? waiter = null)
    {
        if (Volatile.Read(ref _dead) != 0) throw new IOException("The bridge is gone.");
        try
        {
            if (Interlocked.Exchange(ref _pendingUsage, null) is { } usage)
                await WriteAsync(NativeFrameCodec.Encode(new(++_sequence, NativeFrameTypes.Usage, Usage: usage)));
            var sequence = ++_sequence;
            if (waiter is not null) lock (_waiting) _waiting.Add(sequence, waiter);
            var bytes = NativeFrameCodec.Encode(build(sequence));
            if (bytes.Length > NativeBridgeLimits.MaxFrameBytes)
                throw new ProviderProtocolException("A native provider event exceeded the bridge's frame limit.");
            await WriteAsync(bytes);
            return sequence;
        }
        catch (Exception exception) when (exception is IOException or OperationCanceledException or ObjectDisposedException)
        {
            // Loss of the stream ends the turn. The server treats its outcome as unknown, whatever happens here.
            Volatile.Write(ref _dead, 1);
            Cancel();
            throw new IOException("The bridge is gone.", exception);
        }
    }

    // Writes abort only with the connection. A cancelled turn still owes its terminal frame.
    private async Task WriteAsync(ReadOnlyMemory<byte> bytes)
    {
        await _output.WriteAsync(bytes, _abort);
        await _output.FlushAsync(_abort);
    }

    private async Task SendAsync(Func<long, NativeFrame> build)
    {
        await _writer.WaitAsync(_abort);
        try { await WriteLockedAsync(build); }
        finally { _writer.Release(); }
    }

    // A lost stream already cancelled the turn; an event with nowhere to go does not change that outcome.
    private async ValueTask EventAsync(Func<long, NativeFrame> build)
    {
        try { await SendAsync(build); }
        catch (Exception exception) when (exception is IOException or OperationCanceledException or ObjectDisposedException) { }
    }

    private async Task<NativeTurnReply> RequestAsync(Func<long, NativeFrame> build, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var waiter = new TaskCompletionSource<NativeTurnReply>(TaskCreationOptions.RunContinuationsAsynchronously);
        long sequence;
        await _writer.WaitAsync(_abort);
        try { sequence = await WriteLockedAsync(build, waiter); }
        catch (IOException) { throw new NativeCallbackFailedException(); }
        finally { _writer.Release(); }
        try
        {
            // Callbacks can outlast any fixed bound (a long tool); the turn's token and the connection bound them.
            var reply = await waiter.Task.WaitAsync(token);
            if (reply.Error == NativeTurnReply.ErrorCancelled) throw new OperationCanceledException(token);
            if (reply.Error is not null) throw new NativeCallbackFailedException();
            return reply;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            lock (_waiting) _waiting.Remove(sequence);
            await EventAsync(next => new(next, NativeFrameTypes.Cancel, Target: sequence));
            throw;
        }
    }

    internal bool Reply(NativeTurnReply reply)
    {
        TaskCompletionSource<NativeTurnReply>? waiter;
        lock (_waiting) if (!_waiting.Remove(reply.Seq, out waiter)) return false;
        waiter.TrySetResult(reply);
        return true;
    }

    /// <summary>False when the turn is already ending, so the instruction was never offered to it.</summary>
    internal async Task<bool> SteerAsync(NativeSteerRequest request, CancellationToken cancellationToken)
    {
        var instruction = new RunSteeringInstruction(request.Content);
        var offered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        // Registered before the write, so CompleteAsync, which closes the channel first, awaits every report of an offered one.
        var outcome = ReportAsync();
        lock (_steeringOutcomes) _steeringOutcomes.Add(outcome);
        try
        {
            await _steering.Writer.WriteAsync(instruction, cancellationToken);
            offered.SetResult(true);
            return true;
        }
        catch (System.Threading.Channels.ChannelClosedException)
        {
            offered.SetResult(false);
            return false;
        }
        catch
        {
            offered.SetResult(false);
            throw;
        }

        // Only an offered instruction gets a frame. A refused or abandoned one is answered by this request's own outcome,
        // and the server has already settled it: a frame naming it would be one the server never expects.
        async Task ReportAsync()
        {
            if (!await offered.Task) return;
            var delivered = await instruction.Delivery;
            await EventAsync(next => new(next, NativeFrameTypes.Steering, Flag: delivered, Id: request.Id));
        }
    }

    private sealed class BridgedSteering(Channel<RunSteeringInstruction> channel) : IRunSteeringSource
    {
        public bool HasPendingInput => channel.Reader.Count > 0;
        public IAsyncEnumerable<RunSteeringInstruction> ReadAllAsync(CancellationToken cancellationToken) => channel.Reader.ReadAllAsync(cancellationToken);
    }

    internal HarnessTurnRequest BuildRequest(NativeTurnStart start, string managedDirectory)
    {
        var callbacks = start.Callbacks;
        return new HarnessTurnRequest(
            start.Messages.Select(message => message.ToMessage()).ToArray(),
            start.SelectedModel,
            start.ContinuationId,
            start.Tools?.Select(tool => new HarnessToolDefinition(tool.Name, tool.Description, tool.InputSchema)).ToArray(),
            ContentDeltaCallback: callbacks.Content ? text => EventAsync(next => new(next, NativeFrameTypes.Content, Text: text)) : null,
            ReasoningDeltaCallback: callbacks.Reasoning ? text => EventAsync(next => new(next, NativeFrameTypes.Reasoning, Text: text)) : null,
            // Never a path from the request: the worker has no workspace, and its managed directory replaces it everywhere.
            WorkingDirectory: managedDirectory,
            MaxCompletionTokens: start.MaxCompletionTokens,
            ToolChoice: start.ToolChoice,
            ReasoningEffort: start.ReasoningEffort,
            ThinkingTokenBudget: start.ThinkingTokenBudget,
            OrderedToolCallback: callbacks.Tool ? OnToolAsync : null,
            ToolCallStartedCallback: callbacks.ToolStarted ? call => EventAsync(next => new(next, NativeFrameTypes.ToolStarted, Call: new(call.CallId, call.Name, "{}"))) : null,
            SubagentActivityCallback: callbacks.Subagent ? activity => EventAsync(next => new(next, NativeFrameTypes.Subagent, Subagent: activity)) : null,
            PromptCaching: start.PromptCaching,
            Steering: callbacks.Steering ? new BridgedSteering(_steering) : null,
            ContextCheckpointResume: start.ContextCheckpointResume,
            OutputCompletedCallback: callbacks.Output ? OnOutputAsync : null,
            UsageUpdatedCallback: callbacks.Usage ? usage => Volatile.Write(ref _pendingUsage, usage) : null,
            Guidance: callbacks.Guidance ? BridgedGuidance() : null,
            RequestLane: start.RequestLane,
            ContinuationScope: start.ContinuationScope,
            SamplingSeed: start.SamplingSeed,
            ContinuationForkTurnId: start.ContinuationForkTurnId,
            ToolCallDeltaCallback: _arguments ? piece => EventAsync(next => new(next, NativeFrameTypes.ToolArguments, Target: piece.Index,
                Call: piece is { CallId: { } id, Name: { } name } ? new(id, name, "") : null,
                Text: piece.Text.Length == 0 ? null : piece.Text, Flag: piece.Dropped ? true : null)) : null);
    }

    private async Task<HarnessToolResult> OnToolAsync(HarnessToolInvocation invocation, CancellationToken token)
    {
        if (invocation.Call.Refusal is { } refusal && !_kept)
            throw new ProviderProtocolException($"Claude Code refused a tool call of the model: {refusal}");
        var reply = await RequestAsync(next => new(next, NativeFrameTypes.Tool,
            Call: NativeWireToolCall.From(invocation.Call), Output: invocation.PrecedingOutput, Step: _steps ? invocation.Step : null), token);
        return (reply.Tool ?? throw new ProviderProtocolException("The server answered a tool callback with no result.")).ToResult();
    }

    private Task OnOutputAsync(IReadOnlyList<HarnessOutputItem> output, CancellationToken token) =>
        RequestAsync(next => new(next, NativeFrameTypes.Output, Output: output), token);

    private GuidanceTransport BridgedGuidance() => new(
        (threadId, token) => RequestAsync(next => new(next, NativeFrameTypes.GuidanceStarted, Text: threadId), token),
        async token =>
        {
            var reply = await RequestAsync(next => new(next, NativeFrameTypes.GuidancePrepare), token);
            if (reply.OfferId is not { } offer) return null;
            return new GuidanceOffer(reply.OfferContent ?? throw new ProviderProtocolException("The server offered guidance with no content."),
                async inner => (await RequestAsync(next => new(next, NativeFrameTypes.GuidanceBeforeSend, Id: offer), inner)).Flag == true,
                (accepted, inner) => RequestAsync(next => new(next, NativeFrameTypes.GuidanceSettled, Id: offer, Flag: accepted), inner));
        },
        token => RequestAsync(next => new(next, NativeFrameTypes.GuidanceCompacted), token));

    internal async Task CompleteAsync(HarnessTurnResult? result, Exception? failure)
    {
        // An instruction the provider accepted must be reported as accepted before the terminal frame ends the stream:
        // the server closes whatever is still unsettled at the end, and that would be a false "not delivered".
        _steering.Writer.TryComplete();
        while (_steering.Reader.TryRead(out var unread)) unread.Close();
        Task[] outcomes;
        lock (_steeringOutcomes) outcomes = _steeringOutcomes.ToArray();
        // The runtime settles what it took before it returns. If it somehow did not, the terminal frame still goes out.
        try { await Task.WhenAll(outcomes).WaitAsync(NativeBridgeLimits.TrailingGrace); }
        catch (TimeoutException) { }
        await _heartbeatStop.CancelAsync();
        await _heartbeat;
        var terminal = (long next) => failure is null
            ? new NativeFrame(next, NativeFrameTypes.Terminal, Result: NativeWireResult.From(result!))
            : new NativeFrame(next, NativeFrameTypes.Terminal, Failure: Described(failure));
        try { await SendAsync(terminal); }
        catch (Exception exception) when (exception is IOException or OperationCanceledException) { /* The server already treats the outcome as unknown. */ }
    }

    private NativeFailure Described(Exception failure)
    {
        var described = NativeFailure.From(failure);
        return _kept || described.Partial is not { Kept: not null } partial ? described : described with { Partial = partial with { Kept = null } };
    }

    public async ValueTask DisposeAsync()
    {
        _steering.Writer.TryComplete();
        await _heartbeatStop.CancelAsync();
        await _heartbeat;
        _cancel.Dispose();
        _heartbeatStop.Dispose();
        _writer.Dispose();
    }
}
