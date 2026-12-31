using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

// Note: a short model-facing line describing a correction the runtime applied, such as
// opening a missing session for a navigation. It is not a diagnostic or an error.
internal sealed record PlaywrightPageResult(
    string Status,
    string Action,
    string Session,
    JsonElement? Result,
    string? Error,
    string? Note = null);

internal sealed record PlaywrightRuntimeRequest(
    Guid AgentId,
    Guid ConversationId,
    PlaywrightPageTool.Arguments Arguments,
    ExecFileFence? FileFence = null,
    Guid? RunId = null);

internal sealed record PlaywrightOwnershipSlot(
    [property: System.Text.Json.Serialization.JsonRequired] Guid AgentId,
    [property: System.Text.Json.Serialization.JsonRequired] Guid ConversationId,
    [property: System.Text.Json.Serialization.JsonRequired] string Session,
    [property: System.Text.Json.Serialization.JsonRequired] ulong SlotId,
    [property: System.Text.Json.Serialization.JsonRequired] ulong ActivityRevision,
    [property: System.Text.Json.Serialization.JsonRequired] bool Open,
    [property: System.Text.Json.Serialization.JsonRequired] bool HasNativeOwner,
    [property: System.Text.Json.Serialization.JsonRequired] bool Preparing,
    [property: System.Text.Json.Serialization.JsonRequired] bool HasActiveOperations,
    [property: System.Text.Json.Serialization.JsonRequired] bool HasUnsettledAction,
    [property: System.Text.Json.Serialization.JsonRequired] bool CleanupInProgress,
    [property: System.Text.Json.Serialization.JsonRequired] bool HasOperationalFailure,
    [property: System.Text.Json.Serialization.JsonRequired] bool SettlementConfirmed,
    [property: System.Text.Json.Serialization.JsonRequired] bool ResourcesRetired);
internal sealed record PlaywrightOwnershipCatalog(
    [property: System.Text.Json.Serialization.JsonRequired] ExecFileFence Fence,
    [property: System.Text.Json.Serialization.JsonRequired] IReadOnlyList<PlaywrightOwnershipSlot> Owners,
    [property: System.Text.Json.Serialization.JsonRequired] int ControlProtocolVersion = ExecRuntimeClient.ControlProtocolVersion);
internal sealed record PlaywrightOwnershipRequest(ExecFileFence FileFence);
internal sealed record PlaywrightScopeCloseRequest(Guid AgentId, Guid? ConversationId, ExecFileFence FileFence,
    [property: System.Text.Json.Serialization.JsonRequired] IReadOnlyList<PlaywrightOwnershipSlot> ExpectedOwners);
internal sealed record PlaywrightScopeCloseResult(
    [property: System.Text.Json.Serialization.JsonRequired] bool SettlementConfirmed,
    [property: System.Text.Json.Serialization.JsonRequired] bool ResourcesRetired,
    [property: System.Text.Json.Serialization.JsonRequired] int OwnersObserved,
    [property: System.Text.Json.Serialization.JsonRequired] bool ControlAdmitted,
    string? Error = null,
    [property: System.Text.Json.Serialization.JsonRequired] int ControlProtocolVersion = ExecRuntimeClient.ControlProtocolVersion);
internal readonly record struct PlaywrightAdmissionStamp(ulong AgentEpoch, ulong ConversationEpoch);

internal sealed record PlaywrightDaemonSession(
    int ProcessId,
    string Workspace,
    string RuntimeSession,
    DateTimeOffset StartedAt);

internal sealed record PlaywrightSessionClosed(
    Guid AgentId,
    Guid ConversationId,
    string Session,
    string Reason,
    DateTimeOffset OccurredAt);

internal static partial class PlaywrightPageRunner
{
    private static readonly TimeSpan DaemonShutdownGrace = TimeSpan.FromSeconds(2);

    internal static async Task<PlaywrightPageResult> ExecuteAsync(
        string workspace,
        Guid conversationId,
        PlaywrightPageTool.Arguments arguments,
        CancellationToken cancellationToken,
        Func<PlaywrightSessionOwner> ownerFactory,
        BrowserOperationContext? operation = null)
    {
        var action = arguments.Action;
        var session = PlaywrightPageTool.SessionLabel(arguments);
        var runtimeSession = PlaywrightPageTool.RuntimeSession(arguments, conversationId);
        var cliArguments = PlaywrightPageTool.CliArguments(arguments, conversationId, workspace);
        try
        {
            if (PlaywrightPageTool.IsOutputPathAction(arguments.Action) && arguments.Path is not null)
            {
                using var parent = WorkspaceFileSystem.OpenParent(workspace, arguments.Path, createParents: true);
            }
            if (arguments.Action == "state_load")
            {
                using var input = WorkspaceFileSystem.OpenFileForRead(arguments.Path!, workspace);
            }
            if (arguments.Action is "upload" or "drop" && arguments.Paths is not null)
            {
                foreach (var path in arguments.Paths)
                {
                    using var input = WorkspaceFileSystem.OpenFileForRead(path, workspace);
                }
            }
            cancellationToken.ThrowIfCancellationRequested();
            using var timeout = new CancellationTokenSource(PlaywrightPageTool.Timeout);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
            try
            {
                var reply = await ownerFactory().ExecuteAsync(cliArguments, linked.Token, operation);
                if (!reply.ActionSettled)
                    return Failure("execution_failed", "Browser action completion is unconfirmed. The session and action remain owned; close this session before sending another action. Do not replay the action.");
                if (reply.StdoutTruncated)
                    return Failure("output_limit_exceeded", $"Playwright result exceeded {PlaywrightPageTool.MaxResultBytes} bytes. Narrow the target, use find, or reduce snapshot depth."
                        // An oversized open keeps its session (ExecuteAsync): opening again would only repeat it.
                        + (arguments.Action == "open" ? " The page is open in this session: do not open it again, inspect it with find or a snapshot of one target." : ""));
                if (reply.StderrTruncated)
                    return Failure("output_limit_exceeded", $"Playwright diagnostics exceeded {PlaywrightPageTool.MaxDiagnosticBytes} bytes.");
                return Interpret(action, session, runtimeSession, reply.ExitCode, reply.Stdout, reply.Stderr);
            }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                return Failure("timed_out", $"Playwright exceeded the {PlaywrightPageTool.Timeout.TotalSeconds:0}-second timeout. The underlying action remains owned until its actual result; wait or close this session before another action.");
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception exception) when (exception is InvalidOperationException or IOException or UnauthorizedAccessException
            or ArgumentException or NotSupportedException or Win32Exception or TimeoutException)
        {
            return Failure("execution_failed", exception.Message);
        }

        PlaywrightPageResult Failure(string status, string error) => new(
            status, action, session, null, Bound(error.Replace(runtimeSession, session, StringComparison.Ordinal)));
    }

    internal const string VideoOrderNote =
        "One video per tab, listed in the order the tabs opened: the order of tab_list, with a tab that was closed while recording still in its place.";

    // Interprets one completed CLI process. Kept separate from process control so the
    // pinned CLI's JSON shapes (including `open`'s nested navigation error) are testable.
    internal static PlaywrightPageResult Interpret(
        string action,
        string session,
        string runtimeSession,
        int exitCode,
        string stdout,
        string stderr)
    {
        JsonElement? parsed = null;
        string? cliError = null;
        if (!string.IsNullOrWhiteSpace(stdout))
        {
            try
            {
                using var document = JsonDocument.Parse(JsonEscapes.RepairSurrogates(stdout), new JsonDocumentOptions
                {
                    MaxDepth = 64
                });
                var root = document.RootElement;
                cliError = CliError(root);
                if (exitCode == 0)
                    parsed = CompactResult(root, action);
            }
            catch (JsonException)
            {
                return Failure("execution_failed", "Playwright returned malformed JSON.");
            }
        }

        if (exitCode != 0)
        {
            var diagnostic = !string.IsNullOrWhiteSpace(cliError)
                ? cliError
                : !string.IsNullOrWhiteSpace(stderr)
                    ? stderr.Trim()
                    : $"Playwright exited with code {exitCode}.";
            return Failure("failed", diagnostic);
        }
        if (parsed is null && action != "close")
            return Failure("execution_failed", "Playwright returned no JSON result.");
        // The CLI names the files of a recording alike ("a.webm", "a-1.webm") and does not say which tab each one shows.
        var severalVideos = action == "video_stop" && parsed is { ValueKind: JsonValueKind.String } videos
            && videos.GetString()!.Split("- [Video](").Length > 2;
        return new PlaywrightPageResult("succeeded", action, session, parsed, null, severalVideos ? VideoOrderNote : null);

        PlaywrightPageResult Failure(string status, string error) => new(
            status,
            action,
            session,
            null,
            Bound(error.Replace(runtimeSession, session, StringComparison.Ordinal)));
    }

    // The CLI reports a failed command as {"isError":true,"error":...}. `open` instead
    // wraps its initial navigation result as {"session","pid","result":{...}}; reading
    // only the root discarded actionable causes such as net::ERR_CONNECTION_REFUSED.
    internal static string? CliError(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) return null;
        if (root.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.String)
            return error.GetString();
        return root.TryGetProperty("result", out var result)
               && result.ValueKind == JsonValueKind.Object
               && result.TryGetProperty("error", out var nested)
               && nested.ValueKind == JsonValueKind.String
            ? nested.GetString()
            : null;
    }

    internal static JsonElement? CompactResult(JsonElement root, string action)
    {
        if (action == "close") return null;
        if (root.ValueKind != JsonValueKind.Object) return root.Clone();
        if (root.TryGetProperty("result", out var result))
        {
            if (action is "evaluate" or "run_code"
                && result.ValueKind == JsonValueKind.String)
            {
                try
                {
                    using var nested = JsonDocument.Parse(
                        JsonEscapes.RepairSurrogates(result.GetString()!),
                        new JsonDocumentOptions { MaxDepth = 64 });
                    return nested.RootElement.Clone();
                }
                catch (JsonException)
                {
                    // Preserve non-JSON text if the CLI ever returns it.
                }
            }
            return result.Clone();
        }
        if (root.EnumerateObject().Count() == 1
            && root.TryGetProperty("snapshot", out var snapshot))
            return snapshot.Clone();
        return root.Clone();
    }

    // Model-facing diagnostics: drop terminal color escapes from Playwright call logs
    // and its injected UtilityScript wrapper frames, which never locate the caller's code.
    private static string Bound(string value) =>
        TextBounds.Truncate(
            UtilityScriptFrame().Replace(TerminalEscape().Replace(value, ""), ""),
            ExecTool.MaxErrorLength);

    [GeneratedRegex("\\x1B\\[[0-?]*[ -/]*[@-~]", RegexOptions.CultureInvariant)]
    private static partial Regex TerminalEscape();

    [GeneratedRegex("\\r?\\n[ \\t]*at UtilityScript\\.[^\\r\\n]*", RegexOptions.CultureInvariant)]
    private static partial Regex UtilityScriptFrame();

    internal static IReadOnlyList<PlaywrightDaemonSession> EnumerateSessionDaemons(
        string workspaceRoot)
    {
        if (!OperatingSystem.IsLinux()) return [];
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspaceRoot));
        var sessions = new List<PlaywrightDaemonSession>();
        foreach (var path in Directory.EnumerateDirectories("/proc"))
        {
            if (!int.TryParse(Path.GetFileName(path), out var processId)) continue;
            Microsoft.Win32.SafeHandles.SafeFileHandle? pinned = null;
            try
            {
                // Pinned across the reads below, so command line, directory and start time
                // all describe one process, not a PID that was reused between them.
                pinned = StartedProcessSignals.Pin(processId);
                if (pinned is null) continue;
                var commandLine = File.ReadAllBytes(Path.Combine(path, "cmdline"));
                if (!TryParseSessionDaemonCommandLine(commandLine, out var runtimeSession))
                    continue;
                var workingDirectory = new DirectoryInfo(
                    Path.Combine(path, "cwd")).ResolveLinkTarget(returnFinalTarget: true);
                if (workingDirectory is null
                    || !TryGetAgentWorkspace(root, workingDirectory.FullName, out var workspace))
                    continue;
                using var process = Process.GetProcessById(processId);
                var startedAt = new DateTimeOffset(process.StartTime.ToUniversalTime());
                if (!StartedProcessSignals.IsAlive(pinned)) continue;
                sessions.Add(new PlaywrightDaemonSession(processId, workspace, runtimeSession, startedAt));
            }
            catch (Exception exception) when (
                exception is IOException or UnauthorizedAccessException
                    or ArgumentException or InvalidOperationException)
            {
                // Processes routinely exit while /proc is being enumerated; the next sweep reads again.
            }
            finally { pinned?.Dispose(); }
        }
        return sessions;
    }

    internal static async Task<bool> TerminateDaemonBestEffortAsync(
        PlaywrightDaemonSession session,
        string workspaceRoot)
    {
        try
        {
            var current = EnumerateSessionDaemons(workspaceRoot)
                .FirstOrDefault(candidate => candidate.ProcessId == session.ProcessId);
            if (current is null
                || !string.Equals(current.Workspace, session.Workspace, StringComparison.Ordinal)
                || !string.Equals(
                    current.RuntimeSession, session.RuntimeSession, StringComparison.Ordinal))
                return current is null;
            bool IsSameDaemon(int processId) => EnumerateSessionDaemons(workspaceRoot).Any(candidate =>
                candidate.ProcessId == processId
                && string.Equals(candidate.Workspace, session.Workspace, StringComparison.Ordinal)
                && string.Equals(candidate.RuntimeSession, session.RuntimeSession, StringComparison.Ordinal));
            if (!await StartedProcessSignals.TerminateIdentifiedGroupAsync(session.ProcessId, IsSameDaemon,
                    DaemonShutdownGrace))
                return false;
            return EnumerateSessionDaemons(workspaceRoot)
                .All(candidate => candidate.ProcessId != session.ProcessId);
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException
                or ArgumentException or InvalidOperationException)
        {
            return false;
        }
    }

    internal static bool TryParseSessionDaemonCommandLine(
        ReadOnlySpan<byte> commandLine,
        out string runtimeSession)
    {
        runtimeSession = "";
        try
        {
            if (!PlaywrightProcessObservationReader.TryDaemonCommandLine(
                    new UTF8Encoding(false, true).GetString(commandLine), out var session, out _))
                return false;
            runtimeSession = session!;
            return true;
        }
        catch (DecoderFallbackException)
        {
            return false;
        }
    }

    private static bool TryGetAgentWorkspace(
        string workspaceRoot,
        string workingDirectory,
        out string workspace)
    {
        workspace = "";
        var relative = Path.GetRelativePath(workspaceRoot, Path.GetFullPath(workingDirectory));
        if (relative == "." || Path.IsPathRooted(relative)
                            || relative.StartsWith($"..{Path.DirectorySeparatorChar}",
                                StringComparison.Ordinal)
                            || relative == "..")
            return false;
        var separator = relative.IndexOf(Path.DirectorySeparatorChar);
        var agentSegment = separator < 0 ? relative : relative[..separator];
        if (!Guid.TryParseExact(agentSegment, "D", out _)) return false;
        workspace = Path.Combine(workspaceRoot, agentSegment);
        return true;
    }
}

internal sealed class PlaywrightSessionManager : IAsyncDisposable
{
    internal const int MaximumSessionsPerConversation = 2;
    internal const int MaximumSessions = 8;
    /// <summary>More browsers than this start only while <see cref="FreeMemoryForAnotherSession"/> remains: a container
    /// over its memory limit ends with everything in it, and one browser takes about 300 MB.</summary>
    internal const int SessionsWithoutMemoryCheck = 4;
    internal const long FreeMemoryForAnotherSession = 2L << 30;
    internal static readonly TimeSpan IdleTimeout = TimeSpan.FromMinutes(PlaywrightPageTool.DefaultIdleMinutes);
    internal static readonly TimeSpan UnmanagedSessionLifetime = TimeSpan.FromHours(24);
    private static readonly TimeSpan SweepInterval = TimeSpan.FromMinutes(1);
    /// <summary>A conversation's pages are paused once none of its sessions had an action for this long: an open page
    /// keeps animating and polling, and software rendering takes whole cores from the owner's other work.</summary>
    internal static readonly TimeSpan PauseAfter = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan PauseInterval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan OutputSweepInterval = TimeSpan.FromHours(1);
    internal const string PausedNote =
        "This page was paused: after 2 minutes without a browser action its timers, animation and network handling stop until the next action. To let a page run longer, wait inside run_code (page.waitForTimeout) or record a video.";
    private const string ClosedSessionNote =
        "No browser session was open (never opened, closed, idle-expired or runtime restart), so it was opened at this URL. Earlier cookies, storage and tabs were not restored; use state_load if you saved them.";

    private readonly OwnerWorkspace _workspaces;
    private readonly TimeProvider _timeProvider;
    private readonly Func<string, Guid, PlaywrightPageTool.Arguments, CancellationToken,
        Task<PlaywrightPageResult>>? _runner;
    private readonly Func<string, string, Task<bool>> _terminateSession;
    private readonly Func<IReadOnlyList<PlaywrightDaemonSession>> _listDaemonSessions;
    private readonly Func<PlaywrightDaemonSession, Task<bool>> _terminateDaemon;
    private readonly ILogger? _logger;
    private readonly Action<PlaywrightSessionClosed>? _sessionClosed;
    private readonly Func<string, string, bool, Task<bool>>? _setPaused;
    private readonly Func<long?> _availableMemory;
    private readonly object _sync = new();
    private readonly Dictionary<SessionKey, SessionEntry> _sessions = [];

    internal int LiveSessionCount
    {
        get { lock (_sync) return _sessions.Count; }
    }

    // How many browsers may be open while the container has the memory it has now.
    private int RoomForSessions() => _availableMemory() < FreeMemoryForAnotherSession ? SessionsWithoutMemoryCheck : MaximumSessions;

    private ulong _lastSlotId;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly Task _sweeper;
    private readonly Task _pauser;
    private bool _stopping;
    private int _activeOperations;
    private TaskCompletionSource? _operationsDrained;
    private Task? _disposeTask;
    private ExecFileFence _admissionFence;
    private readonly bool _enforceFence;
    private readonly TrackedFileExecutionRegistry? _executionScopes;
    private readonly Dictionary<Guid, ulong> _agentEpochs = [];
    private readonly Dictionary<(Guid AgentId, Guid ConversationId), ulong> _conversationEpochs = [];
    private readonly SemaphoreSlim _scopeCleanup = new(1, 1);
    private (Guid AgentId, Guid? ConversationId)? _closingScope;
    private DateTimeOffset _outputsSweptAt = DateTimeOffset.MinValue;

    internal PlaywrightSessionManager(
        OwnerWorkspace workspaces,
        TimeProvider? timeProvider = null,
        bool startSweeper = true,
        Func<string, Guid, PlaywrightPageTool.Arguments, CancellationToken,
            Task<PlaywrightPageResult>>? runner = null,
        Func<string, string, Task<bool>>? terminateSession = null,
        Func<IReadOnlyList<PlaywrightDaemonSession>>? listDaemonSessions = null,
        Func<PlaywrightDaemonSession, Task<bool>>? terminateDaemon = null,
        ILogger? logger = null,
        Action<PlaywrightSessionClosed>? sessionClosed = null,
        ExecFileFence? admissionFence = null,
        TrackedFileExecutionRegistry? executionScopes = null,
        Func<string, string, bool, Task<bool>>? setPaused = null,
        Func<long?>? availableMemory = null)
    {
        _workspaces = workspaces;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _runner = runner;
        _enforceFence = runner is null || admissionFence is not null || executionScopes is not null;
        _admissionFence = admissionFence ?? executionScopes?.State().Fence ?? new(RuntimeIdentity.Current.InstanceId, 0);
        _executionScopes = executionScopes;
        // Used only with a substituted runner, which starts no process of its own.
        _terminateSession = terminateSession ?? ((_, _) => Task.FromResult(true));
        _listDaemonSessions = listDaemonSessions
                              ?? (() => PlaywrightPageRunner.EnumerateSessionDaemons(
                                  _workspaces.RootPath));
        _terminateDaemon = terminateDaemon
                           ?? (session => PlaywrightPageRunner.TerminateDaemonBestEffortAsync(
                               session, _workspaces.RootPath));
        _logger = logger;
        _sessionClosed = sessionClosed;
        // Used only with a substituted runner, as above.
        _setPaused = setPaused;
        _availableMemory = availableMemory ?? (() => ContainerMemory.Read()?.Available);
        _sweeper = startSweeper ? RepeatAsync(SweepInterval, SweepIdleAsync) : Task.CompletedTask;
        _pauser = startSweeper ? RepeatAsync(PauseInterval, PauseIdleAsync) : Task.CompletedTask;
    }

    internal async Task<PlaywrightPageResult> ExecuteAsync(
        Guid agentId,
        Guid conversationId,
        PlaywrightPageTool.Arguments arguments,
        CancellationToken cancellationToken,
        ExecFileFence? fence = null,
        Guid? runId = null,
        BrowserOperationContext? browserOperation = null,
        PlaywrightAdmissionStamp? admission = null)
    {
        using var operation = EnterOperation();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _shutdown.Token);
        cancellationToken = linked.Token;
        var key = new SessionKey(agentId, conversationId, arguments.Session ?? "");
        SessionEntry? entry;
        lock (_sync)
        {
            RequireAdmissionFenceLocked(fence, agentId, runId);
            RequireScopeAdmissionLocked(agentId, conversationId, admission);
            if (admission is null) AdvanceActivityLocked(agentId, conversationId);
            if (!_sessions.TryGetValue(key, out entry))
            {
                if (arguments.Action == "status")
                    return ClosedStatusResult(arguments);
                if (arguments.Action != "close" && !StartsSession(arguments.Action))
                    return ResourceResult(arguments, "failed", MissingSessionError(arguments));
                var own = _sessions.Keys.Where(candidate => candidate.AgentId == agentId && candidate.ConversationId == conversationId)
                    .Select(candidate => candidate.Session.Length == 0 ? PlaywrightPageTool.DefaultSession : candidate.Session).ToArray();
                if (own.Length >= MaximumSessionsPerConversation)
                    return ResourceResult(arguments, "resource_limit", $"This conversation already has {MaximumSessionsPerConversation} browser sessions open: {string.Join(", ", own)}. Close one before retrying.");
                // A close starts no browser, so it needs no memory.
                if (_sessions.Count >= (arguments.Action == "close" ? MaximumSessions : RoomForSessions()))
                    return ResourceResult(arguments, "resource_limit", $"The execution environment has no room for another browser ({_sessions.Count} are open). " +
                        (own.Length > 0 ? $"Close this conversation's session first: {own[0]}."
                            : "None is this conversation's; other agents' unused ones close by themselves. Do other work and retry in a few minutes."));
                // Closing a previously untracked daemon owns the same key as
                // opening it. Keep unconfirmed cleanup in normal bounded
                // accounting; a separate temporary gate could close a newer
                // open and then lose the failed cleanup's ownership.
                if (_lastSlotId == ulong.MaxValue)
                    return ResourceResult(arguments, "resource_limit", "Browser ownership identities are exhausted; controlled runtime replacement is required.");
                entry = new SessionEntry(_timeProvider.GetUtcNow(), ++_lastSlotId);
                if (arguments.DefaultIdleMinutes is { } defaultMinutes) entry.IdleLifetime = TimeSpan.FromMinutes(defaultMinutes);
                _sessions.Add(key, entry);
            }
            if (entry.IdleClosing)
                return ResourceResult(arguments, "failed", "Browser session is closing after being idle. Retry open or state_load after cleanup finishes.");
            entry.Users++;
            entry.LastUsed = _timeProvider.GetUtcNow();
        }

        var gateHeld = false;
        var runnerStarted = false;
        var restoringClosedSession = false;
        var navigatingClosedSession = false;
        string? workspace = null;
        try
        {
            await entry.Gate.WaitAsync(cancellationToken);
            gateHeld = true;
            // SemaphoreSlim can grant a queued waiter whose token was cancelled while the
            // previous holder released; cancelled queued work must not start.
            cancellationToken.ThrowIfCancellationRequested();
            // Every call but these two shows the page or acts on it.
            if (entry.SettlingSince is { } since && arguments.Action is not ("close" or "routes")
                && PlaywrightPageTool.SettledAfterAction - _timeProvider.GetElapsedTime(since) is { Ticks: > 0 } rest)
                await Task.Delay(rest, _timeProvider, cancellationToken);
            lock (_sync)
            {
                RequireAdmissionFenceLocked(fence, agentId, runId);
                RequireScopeAdmissionLocked(agentId, conversationId, admission);
                if (entry.ControlClosing)
                    return ResourceResult(arguments, "execution_failed", "This browser session is closing; no action was sent.");
                if (arguments.Action == "status" && !entry.Open)
                    return ClosedStatusResult(arguments);
                if (arguments.Action != "close" && !StartsSession(arguments.Action) && !entry.Open)
                    return ResourceResult(arguments, "failed", MissingSessionError(arguments));
                restoringClosedSession = arguments.Action == "state_load" && !entry.Open;
                navigatingClosedSession = arguments.Action is "goto" or "tab_new" && !entry.Open;
            }
            workspace = _workspaces.EnsureAgentWorkspace(agentId);
            runnerStarted = true;
            bool resumed;
            lock (_sync)
            {
                // open and close replace or end the page instead of continuing it.
                resumed = entry.Paused && arguments.Action is not ("open" or "close");
                entry.Paused = false;
            }
            PlaywrightPageResult result;
            if (restoringClosedSession)
            {
                result = await RunAsync(entry, workspace, conversationId,
                    new PlaywrightPageTool.Arguments("open", Session: arguments.Session),
                    cancellationToken, browserOperation);
                result = result.Status == "succeeded"
                    ? await RunAsync(entry, workspace, conversationId, arguments, cancellationToken, browserOperation)
                    : result with { Action = "state_load" };
            }
            else if (navigatingClosedSession)
            {
                // goto/tab_new on a missing session has one meaning: show this URL. Opening
                // the session at that URL is exactly that page; the note discloses lost state.
                result = await RunAsync(entry, workspace, conversationId,
                    new PlaywrightPageTool.Arguments("open", Url: arguments.Url, Session: arguments.Session),
                    cancellationToken, browserOperation);
                result = result with
                {
                    Action = arguments.Action,
                    Note = result.Status is "succeeded" or "output_limit_exceeded" ? ClosedSessionNote : null
                };
            }
            else
                result = await RunAsync(entry, workspace, conversationId, arguments, cancellationToken, browserOperation);
            if (PlaywrightPageTool.Settles(arguments)) entry.SettlingSince = _timeProvider.GetTimestamp();
            var opening = arguments.Action == "open" || navigatingClosedSession;
            var oversizedOpen = opening
                                && result.Status == "output_limit_exceeded";
            var cleanupRequired = (opening || restoringClosedSession)
                                      && result.Status != "succeeded"
                                      && !oversizedOpen
                                  || _runner is not null && arguments.Action == "close"
                                      && result.Status != "succeeded";
            var cleanupClosed = cleanupRequired && await CloseSessionBestEffortAsync(
                    entry, workspace, conversationId, arguments.Session, operation: browserOperation);
            lock (_sync)
            {
                entry.LastUsed = _timeProvider.GetUtcNow();
                if (opening || restoringClosedSession)
                    entry.Open = result.Status == "succeeded" || oversizedOpen || !cleanupClosed;
                else if (arguments.Action == "close")
                    entry.Open = _runner is null ? entry.Owner is { SettlementConfirmed: false }
                        : result.Status != "succeeded" && !cleanupClosed;
                if (result.Status == "succeeded" && arguments.IdleMinutes is { } idleMinutes)
                    entry.IdleLifetime = TimeSpan.FromMinutes(idleMinutes);
                entry.Recordings = !entry.Open || opening ? 0 : (result.Status, arguments.Action) switch
                {
                    ("succeeded", "video_start") => entry.Recordings | 1,
                    ("succeeded", "video_stop") => entry.Recordings & ~1,
                    ("succeeded", "trace_start") => entry.Recordings | 2,
                    ("succeeded", "trace_stop") => entry.Recordings & ~2,
                    _ => entry.Recordings
                };
                // Once per session: the rule does not change, and every result stays in the conversation.
                if (resumed && !entry.PauseNoted)
                {
                    entry.PauseNoted = true;
                    result = result with { Note = result.Note is null ? PausedNote : $"{result.Note} {PausedNote}" };
                }
            }
            return result.Status == "timed_out"
                   && entry.Open
                   && arguments.Action is not ("open" or "close")
                   && !navigatingClosedSession
                ? WithRetainedSessionGuidance(result)
                : result;
        }
        catch
        {
            if (runnerStarted && (arguments.Action is "open" or "close" || restoringClosedSession
                                  || navigatingClosedSession))
            {
                var interruptedClosed = await CloseSessionBestEffortAsync(
                    entry, workspace!, conversationId, arguments.Session, operation: browserOperation);
                lock (_sync) entry.Open = !interruptedClosed;
            }
            throw;
        }
        finally
        {
            bool dispose;
            lock (_sync) dispose = LeaveLocked(key, entry);
            if (gateHeld) entry.Gate.Release();
            if (dispose) entry.Gate.Dispose();
        }
    }

    // Ends one use of an entry; true when that was the last use of a closed one, which is then forgotten and whose
    // gate the caller disposes.
    private bool LeaveLocked(SessionKey key, SessionEntry entry)
    {
        entry.Users--;
        return !entry.Open && entry.Owner is null && entry.Users == 0
            && _sessions.TryGetValue(key, out var current) && ReferenceEquals(current, entry) && _sessions.Remove(key);
    }

    internal void AdvanceAdmissionGeneration(ExecFileFence fence)
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_stopping, this);
            if (fence.RuntimeInstanceId != _admissionFence.RuntimeInstanceId
                || fence.Generation < _admissionFence.Generation)
                throw new InvalidOperationException("Browser admission generation cannot move backwards or change runtime identity.");
            // Conversation owners and already admitted actions survive a server
            // restart. New/queued RPCs must use this generation; each existing
            // owner still fences a pending or unconfirmed backend action.
            if (fence.Generation != _admissionFence.Generation)
            {
                _agentEpochs.Clear();
                _conversationEpochs.Clear();
            }
            _admissionFence = fence;
        }
    }

    internal PlaywrightAdmissionStamp CaptureAdmission(Guid agentId, Guid conversationId, ExecFileFence fence, Guid runId)
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_stopping, this);
            RequireAdmissionFenceLocked(fence, agentId, runId);
            RequireScopeAdmissionLocked(agentId, conversationId, null);
            AdvanceActivityLocked(agentId, conversationId);
            return CurrentStampLocked(agentId, conversationId);
        }
    }

    private PlaywrightAdmissionStamp CurrentStampLocked(Guid agentId, Guid conversationId) => new(
        _agentEpochs.GetValueOrDefault(agentId), _conversationEpochs.GetValueOrDefault((agentId, conversationId)));

    private void AdvanceActivityLocked(Guid agentId, Guid conversationId)
    {
        var entries = _sessions.Where(item => item.Key.AgentId == agentId && item.Key.ConversationId == conversationId)
            .Select(item => item.Value).ToArray();
        if (entries.Any(entry => entry.ActivityRevision == ulong.MaxValue))
            throw new InvalidOperationException("Browser activity identities are exhausted; controlled runtime replacement is required.");
        foreach (var entry in entries) entry.ActivityRevision++;
    }

    internal PlaywrightOwnershipCatalog GetOwnership(ExecFileFence fence)
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_stopping, this);
            if (fence != _admissionFence) throw new InvalidOperationException("Browser ownership catalogue runtime/generation is stale.");
            // Every resident reservation is included, not just non-null native
            // pointers. Creation, queued users and failed cleanup remain owned
            // here until all consumers and actual resources have retired.
            return new(_admissionFence, Array.AsReadOnly(_sessions.Select(item =>
            {
                var entry = item.Value;
                var owner = entry.Owner;
                var native = owner?.Observe() ?? default;
                return new PlaywrightOwnershipSlot(item.Key.AgentId, item.Key.ConversationId, item.Key.Session,
                    entry.SlotId, entry.ActivityRevision, entry.Open, owner is not null,
                    entry.OwnerCreation?.Task.IsCompleted == false, entry.Users != 0, native.HasUnsettledAction,
                    entry.IdleClosing || native.CleanupInProgress || _closingScope is { } closing
                        && closing.AgentId == item.Key.AgentId
                        && (closing.ConversationId is null || closing.ConversationId == item.Key.ConversationId),
                    entry.CleanupFailure is not null || native.HasOperationalFailure,
                    native.SettlementConfirmed, native.ResourcesRetired);
            }).ToArray()));
        }
    }

    private void RequireExpectedOwnersLocked(Guid agentId, Guid? conversationId,
        IReadOnlyList<PlaywrightOwnershipSlot> expected, ExecFileFence fence)
    {
        if (fence != _admissionFence) throw new InvalidOperationException("Browser cleanup runtime/generation is stale.");
        if (expected is null || expected.Count is < 1 or > MaximumSessions
            || expected.Any(item => item is null || item.AgentId != agentId
                || conversationId is not null && item.ConversationId != conversationId || item.SlotId == 0)
            || expected.Select(item => (item.AgentId, item.ConversationId, item.Session)).Distinct().Count() != expected.Count)
            throw new ArgumentException("Browser cleanup requires its complete, nonempty captured ownership set.");
        var current = _sessions.Where(item => item.Key.AgentId == agentId
            && (conversationId is null || item.Key.ConversationId == conversationId)).ToArray();
        if (current.Length != expected.Count || current.Any(item => !expected.Any(captured =>
            captured.AgentId == item.Key.AgentId && captured.ConversationId == item.Key.ConversationId
            && captured.Session == item.Key.Session && captured.SlotId == item.Value.SlotId
            && captured.ActivityRevision == item.Value.ActivityRevision)))
            throw new InvalidOperationException("Browser ownership changed after its catalogue was captured; no cleanup was admitted.");
    }

    private void RequireScopeAdmissionLocked(Guid agentId, Guid conversationId, PlaywrightAdmissionStamp? stamp)
    {
        if (_closingScope is { } closing && closing.AgentId == agentId
                && (closing.ConversationId is null || closing.ConversationId == conversationId)
            || stamp is { } expected && expected != CurrentStampLocked(agentId, conversationId))
            throw new InvalidOperationException("Browser scope cleanup fenced this admission; no action was dispatched.");
    }

    internal async Task<PlaywrightScopeCloseResult> CloseManagedScopeAsync(
        Guid agentId, Guid? conversationId, ExecFileFence fence,
        IReadOnlyList<PlaywrightOwnershipSlot> expectedOwners, CancellationToken token)
    {
        using var operation = EnterOperation();
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token, _shutdown.Token);
        token = lifetime.Token;
        if (agentId == Guid.Empty || conversationId == Guid.Empty)
            throw new ArgumentException("Browser cleanup scope identities are invalid.");
        if (!_scopeCleanup.Wait(0))
            return new(false, false, 0, false, "Another browser scope cleanup is in progress; no cleanup request was admitted.");
        (SessionKey Key, SessionEntry Entry)[] selected = [];
        try
        {
            lock (_sync)
            {
                try { RequireExpectedOwnersLocked(agentId, conversationId, expectedOwners, fence); }
                catch (InvalidOperationException failure)
                { return new(false, false, 0, false, failure.Message); }
                if (expectedOwners.Any(item => item.ActivityRevision == ulong.MaxValue))
                    return new(false, false, 0, false, "Browser activity identities are exhausted; controlled runtime replacement is required.");
                const int maximumFences = 65_536;
                var current = conversationId is { } conversation
                    ? _conversationEpochs.GetValueOrDefault((agentId, conversation)) : _agentEpochs.GetValueOrDefault(agentId);
                var exists = conversationId is { } existingConversation
                    ? _conversationEpochs.ContainsKey((agentId, existingConversation)) : _agentEpochs.ContainsKey(agentId);
                if (current == ulong.MaxValue || !exists && _agentEpochs.Count + _conversationEpochs.Count >= maximumFences)
                    return new(false, false, 0, false, "Browser cleanup admission fences are exhausted; controlled runtime recovery is required.");
                if (conversationId is { } selectedConversation) _conversationEpochs[(agentId, selectedConversation)] = current + 1;
                else _agentEpochs[agentId] = current + 1;
                _closingScope = (agentId, conversationId);
                selected = _sessions.Where(item => item.Key.AgentId == agentId
                        && (conversationId is null || item.Key.ConversationId == conversationId))
                    .Select(item => (item.Key, item.Value)).ToArray();
                foreach (var item in selected)
                {
                    item.Entry.ActivityRevision++;
                    item.Entry.ControlClosing = true;
                    item.Entry.Users++;
                }
            }
            var accepted = expectedOwners.Select(item => item with { ActivityRevision = item.ActivityRevision + 1 }).ToArray();
            void RevalidateAcceptedLocked()
            {
                if (fence != _admissionFence)
                    throw new InvalidOperationException("Browser cleanup runtime/generation changed while owned cleanup was joining.");
                foreach (var item in _sessions.Where(item => item.Key.AgentId == agentId
                    && (conversationId is null || item.Key.ConversationId == conversationId)))
                    if (!accepted.Any(captured => captured.AgentId == item.Key.AgentId
                        && captured.ConversationId == item.Key.ConversationId && captured.Session == item.Key.Session
                        && captured.SlotId == item.Value.SlotId && captured.ActivityRevision == item.Value.ActivityRevision))
                        throw new InvalidOperationException("Browser ownership changed while its cleanup was joining; no further cleanup was sent.");
                // Sibling cleanup may already have retired and removed its
                // exact slot. Such IDs never reappear; live replacements above
                // are rejected rather than mistaken for that retired owner.
                foreach (var item in selected)
                    if (!_sessions.ContainsKey(item.Key)
                        && (item.Entry.Owner is not null || item.Entry.Open || item.Entry.Users != 0))
                        throw new InvalidOperationException("An unsettled browser reservation disappeared during cleanup.");
            }
            // At most MaximumSessions independent owners: join every selected cleanup and
            // report the full set rather than serializing their native deadlines.
            var outcomes = await Task.WhenAll(selected.Select(async item =>
            {
                var gateHeld = false;
                try
                {
                    Task? creation;
                    lock (_sync) creation = item.Entry.OwnerCreation?.Task;
                    if (creation is not null) await creation.WaitAsync(token);
                    lock (_sync) RevalidateAcceptedLocked();
                    var workspace = Path.Combine(_workspaces.RootPath, item.Key.AgentId.ToString("D"));
                    // Stop the actual owner first; an in-flight CLI then wakes
                    // its observer and releases the normal session gate.
                    if (item.Entry.Owner is not null)
                        await CloseSessionBestEffortAsync(item.Entry, workspace, item.Key.ConversationId,
                            string.IsNullOrEmpty(item.Key.Session) ? null : item.Key.Session);
                    await item.Entry.Gate.WaitAsync(token);
                    gateHeld = true;
                    lock (_sync) RevalidateAcceptedLocked();
                    var retired = await CloseSessionBestEffortAsync(item.Entry, workspace, item.Key.ConversationId,
                        string.IsNullOrEmpty(item.Key.Session) ? null : item.Key.Session);
                    var settled = retired || item.Entry.Owner?.SettlementConfirmed == true;
                    item.Entry.Open = !settled;
                    return (Settled: settled, Retired: retired, Failure: item.Entry.CleanupFailure);
                }
                catch (Exception failure)
                {
                    return (Settled: item.Entry.Owner?.SettlementConfirmed == true
                        || item.Entry.Owner is null && !item.Entry.Open,
                        Retired: false, Failure: (Exception?)failure);
                }
                finally
                {
                    bool remove;
                    lock (_sync) remove = LeaveLocked(item.Key, item.Entry);
                    if (gateHeld) item.Entry.Gate.Release();
                    if (remove) item.Entry.Gate.Dispose();
                }
            }));
            var retiredAll = outcomes.All(outcome => outcome.Retired);
            var settledAll = outcomes.All(outcome => outcome.Settled);
            var failures = outcomes.Where(outcome => outcome.Failure is not null).Select(outcome => outcome.Failure!.Message).ToArray();
            return new(settledAll, retiredAll, selected.Length, true,
                failures.Length == 0 ? retiredAll ? null : "Native browser cleanup remains unconfirmed."
                    : TextBounds.BoundDiagnostic(string.Join("; ", failures), ExecTool.MaxErrorLength));
        }
        finally
        {
            lock (_sync) _closingScope = null;
            _scopeCleanup.Release();
        }
    }

    private void RequireAdmissionFenceLocked(ExecFileFence? fence, Guid agentId, Guid? runId)
    {
        if (_enforceFence && fence != _admissionFence)
            throw new InvalidOperationException("Native browser runtime/generation fence is stale; no action was dispatched.");
        if (_executionScopes is not null)
        {
            if (fence is null || runId is null || runId == Guid.Empty)
                throw new ArgumentException("Native browser admission requires its current agent/run scope and runtime fence.");
            _executionScopes.ValidateForegroundScope(fence, agentId, runId.Value);
        }
    }

    private async Task<PlaywrightPageResult> RunAsync(SessionEntry entry, string workspace,
        Guid conversationId, PlaywrightPageTool.Arguments arguments, CancellationToken token,
        BrowserOperationContext? operation)
    {
        if (_runner is not null) return await _runner(workspace, conversationId, arguments, token);
        var session = PlaywrightPageTool.RuntimeSession(arguments, conversationId);
        try
        {
            if (arguments.Action == "close")
            {
                if (entry.Owner is null)
                {
                    if (FindDaemon(workspace, session) is not null)
                        return NativeFailure(arguments, "The matching browser session has no native owner. Close it through its original manual owner; it was not adopted or terminated.");
                    return new("succeeded", "close", PlaywrightPageTool.SessionLabel(arguments),
                        JsonSerializer.SerializeToElement(new { open = false, ownedEffectsAdmitted = false }), null);
                }
                PlaywrightPageResult? receipt = null;
                try
                {
                    if (!entry.Owner.HasUnsettledAction && await IsOwnedDaemonAsync(entry.Owner, workspace, session, token))
                        receipt = await PlaywrightPageRunner.ExecuteAsync(workspace, conversationId, arguments,
                            token, () => entry.Owner!, operation);
                }
                catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or InvalidOperationException
                    or ArgumentException or NotSupportedException or Win32Exception or TimeoutException)
                {
                    // An ambiguous alias never authorizes a CLI request to a
                    // foreign daemon. Our actual native tree can still close.
                    receipt = NativeFailure(arguments, failure.Message);
                }
                var closed = await CloseSessionBestEffortAsync(entry, workspace, conversationId, arguments.Session, operation: operation);
                if (!closed)
                    return NativeFailure(arguments, "Native browser descendant settlement or resource retirement is unconfirmed. Ownership remains retained; inspect the runtime before retrying.");
                if (entry.CleanupFailure is not null)
                    return NativeFailure(arguments, "Browser descendants are stopped, but native control/cleanup failed: " + entry.CleanupFailure.Message);
                return receipt is { Status: not "succeeded" } ? receipt with
                {
                    Note = "Native browser descendant settlement and resource retirement are confirmed; the CLI command failure remains visible."
                } : new("succeeded", "close", PlaywrightPageTool.SessionLabel(arguments),
                    JsonSerializer.SerializeToElement(new { open = false, processSettlementConfirmed = true }), null);
            }

            if (arguments.Action == "open" && entry.Owner is not null)
            {
                if (!await CloseSessionBestEffortAsync(entry, workspace, conversationId, arguments.Session, operation: operation)
                    || entry.CleanupFailure is not null)
                    return NativeFailure(arguments, "The preceding native browser owner could not retire cleanly; no replacement browser was started.");
            }
            if (entry.Owner is null)
            {
                if (FindDaemon(workspace, session) is not null)
                    return NativeFailure(arguments, "The matching session was started outside this native owner. It was not adopted; close it through its original manual owner or choose another session alias.");
            }
            else
            {
                if (entry.Owner.HasUnsettledAction)
                    return NativeFailure(arguments, "The preceding browser action is still running or unconfirmed. No new action was sent; wait for its actual result or close this session.");
                if (!await IsOwnedDaemonAsync(entry.Owner, workspace, session, token))
                {
                    await CloseSessionBestEffortAsync(entry, workspace, conversationId, arguments.Session, operation: operation);
                    return NativeFailure(arguments, "The browser daemon is no longer open. Its owned resources were reconciled; open the session again before another action.");
                }
            }
            PlaywrightSessionOwner Owner()
            {
                TaskCompletionSource creation;
                lock (_sync)
                {
                    if (entry.ControlClosing) throw new InvalidOperationException("Browser scope is closing; no owner was started.");
                    if (entry.Owner is not null) return entry.Owner;
                    entry.OwnerCreation = creation = new(TaskCreationOptions.RunContinuationsAsynchronously);
                }
                try
                {
                    var created = new PlaywrightSessionOwner(workspace, session);
                    lock (_sync)
                    {
                        entry.Owner = created;
                        if (entry.ControlClosing) throw new InvalidOperationException("Browser scope closed during owner preparation; no CLI action was sent.");
                        return created;
                    }
                }
                finally { creation.TrySetResult(); }
            }
            var result = await PlaywrightPageRunner.ExecuteAsync(workspace, conversationId, arguments, token, Owner, operation);
            if (arguments.Action == "open" && result.Status is "succeeded" or "output_limit_exceeded")
            {
                if (entry.Owner is null || !await IsOwnedDaemonAsync(entry.Owner, workspace, session, token))
                    return NativeFailure(arguments, "The CLI acknowledged startup without a currently owned daemon; no browser session was admitted.");
            }
            return result;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or InvalidOperationException
            or ArgumentException or NotSupportedException or Win32Exception or TimeoutException)
        {
            return NativeFailure(arguments, failure.Message);
        }
    }

    private PlaywrightProcessObservation? FindDaemon(string workspace, string session)
    {
        var scan = PlaywrightProcessObservationReader.Scan(_workspaces.RootPath);
        if (!scan.Complete)
            throw new IOException("Browser process inspection is incomplete; absence and cleanup cannot be inferred (" + scan.Error + ").");
        var found = scan.Observations.Where(item => item.Kind == PlaywrightProcessObservationKind.Daemon
            && string.Equals(item.Workspace, workspace, StringComparison.Ordinal)
            && string.Equals(item.RuntimeSession, session, StringComparison.Ordinal)).ToArray();
        if (found.Length > 1)
            throw new IOException("Multiple daemons match this browser session; ownership is ambiguous and no action was sent.");
        return found.SingleOrDefault();
    }

    private async Task<bool> IsOwnedDaemonAsync(PlaywrightSessionOwner owner,
        string workspace, string session, CancellationToken token)
    {
        var daemon = FindDaemon(workspace, session);
        if (daemon is null) return false;
        if (daemon.StartTicks is not ulong started)
            throw new IOException("Browser daemon lifetime identity is unavailable.");
        var authority = await owner.InspectAsync(daemon.ProcessId, started, token);
        return authority switch
        {
            PlaywrightProcessAuthority.Owned => true,
            PlaywrightProcessAuthority.Gone => false,
            _ => throw new IOException("The matching browser daemon is unowned or its authority is unknown; no action was sent.")
        };
    }

    private static PlaywrightPageResult NativeFailure(PlaywrightPageTool.Arguments arguments, string failure) => new(
        "execution_failed", arguments.Action, PlaywrightPageTool.SessionLabel(arguments), null,
        TextBounds.BoundDiagnostic(failure, ExecTool.MaxErrorLength));

    private async Task<bool> CloseSessionBestEffortAsync(
        SessionEntry entry,
        string workspace,
        Guid conversationId,
        string? session,
        CancellationToken cancellationToken = default,
        BrowserOperationContext? operation = null)
    {
        if (_runner is null)
        {
            if (entry.Owner is null) return true; // No native effects were admitted under this entry.
            var owner = entry.Owner;
            var outcome = await owner.CloseAsync();
            if (!outcome.SettlementConfirmed)
                operation?.Register(owner.Settlement, () => owner.PendingLive);
            entry.CleanupFailure = outcome.Failure;
            if (outcome.SettlementConfirmed) entry.Open = false;
            if (outcome.ResourcesRetired) entry.Owner = null;
            if (outcome.Failure is not null && _logger?.IsEnabled(LogLevel.Warning) == true)
                _logger.LogWarning(outcome.Failure,
                    "Native browser owner cleanup: settlement {SettlementConfirmed}, resources retired {ResourcesRetired}",
                    outcome.SettlementConfirmed, outcome.ResourcesRetired);
            return outcome.ResourcesRetired;
        }
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken, timeout.Token);
        Exception? closeFailure = null;
        try
        {
            var result = await _runner(
                workspace,
                conversationId,
                new PlaywrightPageTool.Arguments("close", Session: session),
                linked.Token);
            if (result.Status == "succeeded") return true;
        }
        catch (Exception exception)
        {
            closeFailure = exception;
        }
        if (cancellationToken.IsCancellationRequested) return false;

        var terminated = await _terminateSession(
            workspace,
            PlaywrightPageTool.RuntimeSession(
                new PlaywrightPageTool.Arguments("close", Session: session), conversationId));
        if (!terminated)
        {
            if (closeFailure is null)
            {
                if (_logger?.IsEnabled(LogLevel.Warning) == true)
                    _logger.LogWarning(
                        "Browser session cleanup failed; Harness will retain and retry the session");
            }
            else
            {
                if (_logger?.IsEnabled(LogLevel.Warning) == true)
                    _logger.LogWarning(
                        closeFailure,
                        "Browser session cleanup failed; Harness will retain and retry the session");
            }
        }
        return terminated;
    }

    internal async Task SweepIdleAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        using var operation = EnterOperation();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _shutdown.Token);
        cancellationToken = linked.Token;
        SessionKey[] candidates;
        lock (_sync)
        {
            candidates = _sessions
                .Where(pair => pair.Value.Open
                               && pair.Value.Owner?.HasUnsettledAction != true
                               && now - pair.Value.LastUsed >= pair.Value.IdleLifetime)
                .Select(pair => pair.Key)
                .ToArray();
        }
        foreach (var key in candidates)
        {
            SessionEntry? entry;
            lock (_sync)
            {
                if (!_sessions.TryGetValue(key, out entry)
                    || !entry.Open
                    || entry.Owner?.HasUnsettledAction == true
                    || now - entry.LastUsed < entry.IdleLifetime
                    || entry.IdleClosing)
                    continue;
                entry.IdleClosing = true;
                entry.Users++;
            }
            var gateHeld = false;
            var removed = false;
            var closureConfirmed = false;
            try
            {
                await entry.Gate.WaitAsync(cancellationToken);
                gateHeld = true;
                lock (_sync)
                {
                    if (!entry.Open || now - entry.LastUsed < entry.IdleLifetime)
                    {
                        entry.IdleClosing = false;
                        continue;
                    }
                }
                var workspace = Path.Combine(_workspaces.RootPath, key.AgentId.ToString("D"));
                var closed = await CloseSessionBestEffortAsync(
                    entry,
                    workspace,
                    key.ConversationId,
                    string.IsNullOrEmpty(key.Session) ? null : key.Session,
                    cancellationToken);
                lock (_sync) entry.Open = !closed;
                closureConfirmed = closed;
            }
            catch (Exception exception) when (IsOperationalFailure(exception))
            {
                if (_logger?.IsEnabled(LogLevel.Warning) == true)
                    _logger.LogWarning(
                        exception,
                        "Idle browser session cleanup failed; Harness will retry it");
            }
            finally
            {
                lock (_sync)
                {
                    entry.IdleClosing = false;
                    removed = LeaveLocked(key, entry);
                }
                if (gateHeld) entry.Gate.Release();
                if (removed) entry.Gate.Dispose();
            }
            if (closureConfirmed)
                ReportClosed(key, "idle");
        }
        await SweepUnmanagedSessionsAsync(now, cancellationToken);
        if (now - _outputsSweptAt < OutputSweepInterval) return;
        _outputsSweptAt = now;
        SweepOutputs(now, cancellationToken);
    }

    // Expired browser files of agents that have no browser now, managed or their own: an open one may still write or
    // record into what it began earlier.
    private void SweepOutputs(DateTimeOffset now, CancellationToken cancellationToken)
    {
        try
        {
            var inUse = _listDaemonSessions().Select(daemon => daemon.Workspace).ToHashSet(StringComparer.Ordinal);
            lock (_sync) inUse.UnionWith(_sessions.Keys.Select(key => Path.Combine(_workspaces.RootPath, key.AgentId.ToString("D"))));
            foreach (var workspace in Directory.EnumerateDirectories(_workspaces.RootPath))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!Guid.TryParseExact(Path.GetFileName(workspace), "D", out _) || inUse.Contains(workspace)
                    || PlaywrightDirectUse.IsActive(workspace)) continue;
                try { PlaywrightOutputRetention.Sweep(workspace, now); }
                catch (Exception exception) when (IsOperationalFailure(exception)) { Report(exception); }
            }
        }
        catch (Exception exception) when (IsOperationalFailure(exception)) { Report(exception); }

        void Report(Exception exception)
        {
            if (_logger?.IsEnabled(LogLevel.Warning) == true)
                _logger.LogWarning(exception, "Expired browser files could not be removed; Harness will retry it");
        }
    }

    /// <summary>Pauses the pages of conversations that stopped using their browser, and resumes those of an agent that
    /// runs <c>playwright-cli</c> itself. A managed action needs no resume here: the native owner continues the browser
    /// before it runs one.</summary>
    internal async Task PauseIdleAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        using var operation = EnterOperation();
        (SessionKey Key, SessionEntry Entry)[] candidates;
        lock (_sync)
            candidates = _sessions.Where(pair => CanPause(pair.Value) && (pair.Value.Paused || IsConversationIdle(pair.Key)))
                .Select(pair => (pair.Key, pair.Value)).ToArray();
        foreach (var (key, entry) in candidates)
        {
            var workspace = Path.Combine(_workspaces.RootPath, key.AgentId.ToString("D"));
            var pause = !PlaywrightDirectUse.IsActive(workspace);
            PlaywrightSessionOwner? owner;
            lock (_sync)
            {
                // Checked again: the candidates before this one took time, in which the session may have been used.
                if (!CanPause(entry)) continue;
                if (!pause) entry.LastOtherUse = now;
                if (entry.Paused == pause || pause && !IsConversationIdle(key)) continue;
                // Counted before its gate is touched: a closed entry's last user disposes the gate.
                entry.Users++;
                owner = entry.Owner;
            }
            var gateHeld = false;
            try
            {
                gateHeld = entry.Gate.Wait(0, CancellationToken.None);
                if (!gateHeld) continue; // An action came first.
                var paused = _runner is null
                    ? await owner!.SetPausedAsync(pause, cancellationToken)
                    : await _setPaused!(workspace, key.Session, pause);
                lock (_sync)
                {
                    entry.Paused = paused;
                    // A browser that could not be stopped keeps running; the next try follows another idle period.
                    if (pause && !paused) entry.LastOtherUse = now;
                }
            }
            catch (Exception exception) when (IsOperationalFailure(exception) || exception is TimeoutException)
            {
                lock (_sync) entry.LastOtherUse = now;
                if (_logger?.IsEnabled(LogLevel.Warning) == true)
                    _logger.LogWarning(exception, "An idle browser session could not be paused or resumed");
            }
            finally
            {
                bool dispose;
                lock (_sync) dispose = LeaveLocked(key, entry);
                if (gateHeld) entry.Gate.Release();
                if (dispose) entry.Gate.Dispose();
            }
        }

        bool CanPause(SessionEntry entry) =>
            entry is { Open: true, Users: 0, IdleClosing: false, ControlClosing: false, Recordings: 0 }
            && (_runner is null ? entry.Owner is { HasUnsettledAction: false } : _setPaused is not null);

        // Two sessions of one conversation often talk to each other (two players, two accounts).
        bool IsConversationIdle(SessionKey key) => _sessions
            .Where(pair => pair.Key.AgentId == key.AgentId && pair.Key.ConversationId == key.ConversationId)
            .All(pair => pair.Value.Users == 0 && now - pair.Value.LastUsed >= PauseAfter && now - pair.Value.LastOtherUse >= PauseAfter);
    }

    private async Task SweepUnmanagedSessionsAsync(
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<PlaywrightDaemonSession> daemons;
        try
        {
            daemons = _listDaemonSessions();
        }
        catch (Exception exception) when (IsOperationalFailure(exception))
        {
            if (_logger?.IsEnabled(LogLevel.Warning) == true)
                _logger.LogWarning(
                    exception,
                    "Playwright daemon reconciliation failed; Harness will retry it");
            return;
        }

        HashSet<SessionIdentity> tracked;
        lock (_sync)
        {
            tracked = _sessions.Keys.Select(key => new SessionIdentity(
                Path.Combine(_workspaces.RootPath, key.AgentId.ToString("D")),
                PlaywrightPageTool.RuntimeSession(
                    new PlaywrightPageTool.Arguments(
                        "status", Session: string.IsNullOrEmpty(key.Session)
                            ? null
                            : key.Session),
                    key.ConversationId))).ToHashSet();
        }
        var unmanaged = daemons
            .OrderByDescending(daemon => daemon.StartedAt)
            .ThenByDescending(daemon => daemon.ProcessId)
            .Where(daemon => !tracked.Remove(new SessionIdentity(
                daemon.Workspace, daemon.RuntimeSession)))
            .OrderBy(daemon => daemon.StartedAt)
            .ThenBy(daemon => daemon.ProcessId)
            .ToArray();
        var terminated = new HashSet<int>();
        foreach (var daemon in unmanaged.Where(daemon =>
                     now - daemon.StartedAt >= UnmanagedSessionLifetime))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (await TerminateUnmanagedDaemonAsync(daemon))
                terminated.Add(daemon.ProcessId);
        }

        var excess = daemons.Count - terminated.Count - RoomForSessions();
        if (excess <= 0) return;
        foreach (var daemon in unmanaged)
        {
            if (excess <= 0) break;
            cancellationToken.ThrowIfCancellationRequested();
            if (terminated.Contains(daemon.ProcessId)) continue;
            if (await TerminateUnmanagedDaemonAsync(daemon)) excess--;
        }
    }

    private async Task<bool> TerminateUnmanagedDaemonAsync(PlaywrightDaemonSession daemon)
    {
        try
        {
            var terminated = await _terminateDaemon(daemon);
            if (!terminated)
            {
                if (_logger?.IsEnabled(LogLevel.Warning) == true)
                    _logger.LogWarning(
                        "Unmanaged Playwright session cleanup failed for process {ProcessId}; Harness will retry it",
                        daemon.ProcessId);
            }
            return terminated;
        }
        catch (Exception exception) when (IsOperationalFailure(exception))
        {
            if (_logger?.IsEnabled(LogLevel.Warning) == true)
                _logger.LogWarning(
                    exception,
                    "Unmanaged Playwright session cleanup failed for process {ProcessId}; Harness will retry it",
                    daemon.ProcessId);
            return false;
        }
    }

    private async Task RepeatAsync(TimeSpan interval, Func<DateTimeOffset, CancellationToken, Task> work)
    {
        using var timer = new PeriodicTimer(interval, _timeProvider);
        try
        {
            while (await timer.WaitForNextTickAsync(_shutdown.Token))
                await work(_timeProvider.GetUtcNow(), _shutdown.Token);
        }
        catch (OperationCanceledException) when (_shutdown.IsCancellationRequested)
        {
        }
        catch (ObjectDisposedException exception) when (exception.ObjectName == nameof(PlaywrightSessionManager))
        {
            // Admission is closed before shutdown cancellation is published.
        }
    }

    public ValueTask DisposeAsync()
    {
        TaskCompletionSource completion;
        Task drained;
        lock (_sync)
        {
            if (_disposeTask is not null) return new(_disposeTask);
            _stopping = true;
            completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _disposeTask = completion.Task;
            drained = _operationsDrained?.Task ?? Task.CompletedTask;
        }
        _ = DisposeOwnedAsync(drained, completion);
        return new(completion.Task);
    }

    private async Task DisposeOwnedAsync(Task drained, TaskCompletionSource completion)
    {
        var failures = new List<Exception>();
        try { _shutdown.Cancel(); }
        catch (Exception exception) { failures.Add(exception); }
        try { await _sweeper; }
        catch (Exception exception) { failures.Add(exception); }
        try { await _pauser; }
        catch (Exception exception) { failures.Add(exception); }
        // Includes queued users and cancellation cleanup, not merely the original runner task.
        await drained;
        SessionKey[] keys;
        lock (_sync) keys = _sessions.Keys.ToArray();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        foreach (var key in keys)
        {
            try
            {
                SessionEntry? entry;
                lock (_sync) _sessions.TryGetValue(key, out entry);
                if (entry is null) continue;
                var workspace = Path.Combine(_workspaces.RootPath, key.AgentId.ToString("D"));
                if (!await CloseSessionBestEffortAsync(entry, workspace, key.ConversationId,
                        string.IsNullOrEmpty(key.Session) ? null : key.Session, timeout.Token))
                    throw new InvalidOperationException("Browser session cleanup was not confirmed during runtime shutdown.");
                SessionEntry? removed;
                lock (_sync) _sessions.Remove(key, out removed);
                removed?.Gate.Dispose();
                ReportClosed(key, "runtime_shutdown");
                if (entry.CleanupFailure is not null) failures.Add(entry.CleanupFailure);
            }
            catch (Exception exception)
            {
                failures.Add(exception);
            }
        }
        if (failures.Count > 0)
        {
            // Closed admission and unconfirmed entries remain owned for an explicit disposal retry.
            lock (_sync) _disposeTask = null;
            completion.TrySetException(new AggregateException("Browser runtime shutdown cleanup failed.", failures));
            return;
        }
        _shutdown.Dispose();
        completion.TrySetResult();
    }

    private OperationLease EnterOperation()
    {
        lock (_sync)
        {
            if (_stopping) throw new ObjectDisposedException(nameof(PlaywrightSessionManager));
            if (_activeOperations++ == 0)
                _operationsDrained = new(TaskCreationOptions.RunContinuationsAsynchronously);
            return new(this);
        }
    }

    private void FinishOperation()
    {
        lock (_sync)
        {
            if (--_activeOperations == 0) _operationsDrained!.TrySetResult();
        }
    }

    private sealed class OperationLease(PlaywrightSessionManager owner) : IDisposable
    {
        public void Dispose() => owner.FinishOperation();
    }

    private void ReportClosed(SessionKey key, string reason) =>
        _sessionClosed?.Invoke(new PlaywrightSessionClosed(
            key.AgentId, key.ConversationId,
            string.IsNullOrEmpty(key.Session) ? PlaywrightPageTool.DefaultSession : key.Session,
            reason, _timeProvider.GetUtcNow()));

    // Actions that may create a session: open, state_load (restores into a new one) and
    // URL navigation, whose intended page is fully determined by its own arguments.
    private static bool StartsSession(string action) =>
        action is "open" or "state_load" or "goto" or "tab_new";

    private static string MissingSessionError(PlaywrightPageTool.Arguments arguments) =>
        $"Browser session '{PlaywrightPageTool.SessionLabel(arguments)}' is not open (never opened, closed, " +
        "idle-expired or runtime restart), so there is no page for " +
        $"'{arguments.Action}'. Call {{\"action\":\"open\",\"url\":\"<page URL>\"" +
        (arguments.Session is null ? "" : $",\"session\":\"{arguments.Session}\"") +
        "} (then state_load if you saved state) and retry.";

    // status is a query; a closed session is an answer, not a failed action.
    private static PlaywrightPageResult ClosedStatusResult(PlaywrightPageTool.Arguments arguments) => new(
        "succeeded",
        arguments.Action,
        PlaywrightPageTool.SessionLabel(arguments),
        JsonSerializer.SerializeToElement(new { open = false }),
        null,
        "No browser session is open; open (or goto) a URL to start one.");

    private static PlaywrightPageResult ResourceResult(
        PlaywrightPageTool.Arguments arguments,
        string status,
        string? error) => new(
        status,
        arguments.Action,
        PlaywrightPageTool.SessionLabel(arguments),
        null,
        error);

    private static PlaywrightPageResult WithRetainedSessionGuidance(
        PlaywrightPageResult result)
    {
        const string guidance =
            "The browser session remains open; handle a pending dialog with dialog_accept or dialog_dismiss before retrying if needed.";
        if (string.IsNullOrWhiteSpace(result.Error))
            return result with { Error = guidance };

        var prefixLength = Math.Max(0, ExecTool.MaxErrorLength - guidance.Length - 1);
        var prefix = TextBounds.Truncate(result.Error, prefixLength);
        return result with { Error = $"{prefix} {guidance}" };
    }

    private static bool IsOperationalFailure(Exception exception) =>
        exception is InvalidOperationException or IOException or UnauthorizedAccessException
            or ArgumentException or NotSupportedException or Win32Exception;

    private readonly record struct SessionKey(Guid AgentId, Guid ConversationId, string Session);

    private readonly record struct SessionIdentity(string Workspace, string RuntimeSession);

    private sealed class SessionEntry(DateTimeOffset lastUsed, ulong slotId)
    {
        internal ulong SlotId { get; } = slotId;
        internal ulong ActivityRevision { get; set; }
        internal SemaphoreSlim Gate { get; } = new(1, 1);
        internal DateTimeOffset LastUsed { get; set; } = lastUsed;
        /// <summary>Timestamp of the end of the last action whose effects may still come (<see cref="PlaywrightPageTool.Settles"/>);
        /// belongs to the holder of <see cref="Gate"/>.</summary>
        internal long? SettlingSince { get; set; }
        internal TimeSpan IdleLifetime { get; set; } = IdleTimeout;
        internal int Users { get; set; }
        internal bool Open { get; set; }
        internal bool IdleClosing { get; set; }
        internal PlaywrightSessionOwner? Owner { get; set; }
        internal Exception? CleanupFailure { get; set; }
        internal bool ControlClosing { get; set; }
        internal TaskCompletionSource? OwnerCreation { get; set; }
        /// <summary>A native owner answers for itself; the stored value serves a substituted runner, which has none.</summary>
        internal bool Paused { get => Owner?.IsPaused ?? field; set; }
        internal bool PauseNoted { get; set; }
        /// <summary>Bits of the running recordings (1 video, 2 trace): they show the page while nobody acts on it.</summary>
        internal int Recordings { get; set; }
        /// <summary>When something other than a managed action last kept this browser running.</summary>
        internal DateTimeOffset LastOtherUse { get; set; }
    }
}

/// <summary>Whether a <c>playwright-cli</c> command that an agent started itself (from exec) runs in a workspace now.
/// The image's wrapper leaves <c>.playwright/direct-&lt;pid&gt;</c> before it becomes the CLI. The directory is the
/// agent's own, so a name is only a hint: it can keep the agent's pages running, nothing else.</summary>
internal static class PlaywrightDirectUse
{
    internal const string MarkerPrefix = "direct-";
    private const int MaximumMarkers = 256;

    internal static bool IsActive(string workspace, string processRoot = "/proc")
    {
        try
        {
            return Directory.EnumerateFileSystemEntries(Path.Combine(workspace, ".playwright"), MarkerPrefix + "*")
                .Take(MaximumMarkers).Any(path => int.TryParse(Path.GetFileName(path.AsSpan())[MarkerPrefix.Length..],
                        System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var process)
                    && RunsCli(processRoot, process));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return false; }
    }

    private static bool RunsCli(string processRoot, int process)
    {
        try
        {
            // Any process can be named here, and its arguments may be megabytes long; the CLI's own path comes first.
            using var arguments = File.OpenHandle(Path.Combine(processRoot, process.ToString(System.Globalization.CultureInfo.InvariantCulture), "cmdline"));
            Span<byte> start = stackalloc byte[512];
            return start[..RandomAccess.Read(arguments, start, 0)].IndexOf("playwright-cli"u8) >= 0;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return false; }
    }
}
