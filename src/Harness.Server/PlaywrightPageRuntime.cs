using System.Buffers;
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
    PlaywrightPageTool.Arguments Arguments);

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
    private const string NodeExecutable = "/usr/local/bin/node";
    private const string DaemonScript =
        "/opt/harness-browser/node_modules/playwright-core/lib/entry/cliDaemon.js";

    internal static async Task<PlaywrightPageResult> ExecuteAsync(
        string workspace,
        Guid conversationId,
        PlaywrightPageTool.Arguments arguments,
        CancellationToken cancellationToken)
    {
        var action = arguments.Action;
        var session = PlaywrightPageTool.SessionLabel(arguments);
        var runtimeSession = PlaywrightPageTool.RuntimeSession(arguments, conversationId);
        var cliArguments = PlaywrightPageTool.CliArguments(arguments, conversationId, workspace);
        Process? process = null;
        try
        {
            if (PlaywrightPageTool.IsOutputPathAction(arguments.Action)
                && arguments.Path is not null)
            {
                using var parent = WorkspaceFileSystem.OpenParent(
                    workspace, arguments.Path, createParents: true);
            }
            if (arguments.Action == "state_load")
            {
                using var input = WorkspaceFileSystem.OpenFileForRead(arguments.Path!, workspace);
            }
            if (arguments.Action is "upload" or "drop" && arguments.Paths is not null)
            {
                foreach (var path in arguments.Paths!)
                {
                    using var input = WorkspaceFileSystem.OpenFileForRead(path, workspace);
                }
            }
            process = new Process
            {
                StartInfo = ExecSandbox.BuildPlaywrightStartInfo(workspace, cliArguments),
                EnableRaisingEvents = true
            };
            _ = ExecTool.ApplyEnvironment(process.StartInfo, workspace);
            using var timeout = new CancellationTokenSource(PlaywrightPageTool.Timeout);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken, timeout.Token);
            using var readerShutdown = new CancellationTokenSource();
            cancellationToken.ThrowIfCancellationRequested();
            if (!process.Start())
                return Failure("execution_failed", "Playwright could not be started.");
            var processGroupId = process.Id;
            var stdoutTask = Task.FromResult(new BoundedText("", false));
            var stderrTask = Task.FromResult(new BoundedText("", false));
            try
            {
                process.StandardInput.Close();
                stdoutTask = ReadBoundedAsync(
                    process.StandardOutput.BaseStream, PlaywrightPageTool.MaxResultBytes,
                    readerShutdown.Token);
                stderrTask = ReadBoundedAsync(
                    process.StandardError.BaseStream, PlaywrightPageTool.MaxDiagnosticBytes,
                    readerShutdown.Token);
                await process.WaitForExitAsync(linked.Token);
                var stdout = await stdoutTask.WaitAsync(linked.Token);
                var stderr = await stderrTask.WaitAsync(linked.Token);
                if (stdout.Truncated)
                    return Failure(
                        "output_limit_exceeded",
                        $"Playwright result exceeded {PlaywrightPageTool.MaxResultBytes} bytes. Narrow the target, use find, or reduce snapshot depth.");
                if (stderr.Truncated)
                    return Failure(
                        "output_limit_exceeded",
                        $"Playwright diagnostics exceeded {PlaywrightPageTool.MaxDiagnosticBytes} bytes.");

                return Interpret(action, session, runtimeSession, process.ExitCode, stdout.Text, stderr.Text);
            }
            catch (OperationCanceledException) when (
                timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                await ExecTool.TerminateExecutionAsync(process, processGroupId);
                await ExecTool.FinishReadersBestEffortAsync(
                    process, readerShutdown, stdoutTask, stderrTask);
                return Failure(
                    "timed_out",
                    $"Playwright exceeded the {PlaywrightPageTool.Timeout.TotalSeconds:0}-second timeout.");
            }
            catch (OperationCanceledException)
            {
                await ExecTool.TerminateExecutionAsync(process, processGroupId);
                await ExecTool.FinishReadersBestEffortAsync(
                    process, readerShutdown, stdoutTask, stderrTask);
                throw;
            }
            catch
            {
                await ExecTool.TerminateExecutionAsync(process, processGroupId);
                await ExecTool.FinishReadersBestEffortAsync(
                    process, readerShutdown, stdoutTask, stderrTask);
                throw;
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception) when (
            exception is InvalidOperationException or IOException or UnauthorizedAccessException
                or ArgumentException or NotSupportedException or Win32Exception)
        {
            return Failure("execution_failed", exception.Message);
        }
        finally
        {
            process?.Dispose();
        }

        PlaywrightPageResult Failure(string status, string error) => new(
            status,
            action,
            session,
            null,
            Bound(error.Replace(runtimeSession, session, StringComparison.Ordinal)));
    }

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
                using var document = JsonDocument.Parse(stdout, new JsonDocumentOptions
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
        return new PlaywrightPageResult("succeeded", action, session, parsed, null);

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
                        result.GetString()!,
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

    private static async Task<BoundedText> ReadBoundedAsync(
        Stream stream,
        int maximumBytes,
        CancellationToken cancellationToken)
    {
        var retained = new MemoryStream(Math.Min(maximumBytes, 8_192));
        var buffer = ArrayPool<byte>.Shared.Rent(8_192);
        long total = 0;
        try
        {
            while (true)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(), cancellationToken);
                if (read == 0) break;
                if (total < maximumBytes)
                {
                    var keep = (int)Math.Min(read, maximumBytes - total);
                    retained.Write(buffer, 0, keep);
                }
                total += read;
            }
            return total > maximumBytes
                ? new BoundedText("", true)
                : new BoundedText(new UTF8Encoding(false, true).GetString(
                    retained.GetBuffer(), 0, checked((int)retained.Length)), false);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
            retained.Dispose();
        }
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

    internal static async Task<bool> TerminateSessionBestEffortAsync(
        string workspace,
        string runtimeSession)
    {
        if (!OperatingSystem.IsLinux()) return false;
        try
        {
            var processId = FindSessionDaemonProcessId(workspace, runtimeSession);
            if (processId is null) return true;
            await ExecTool.TerminateProcessGroupAsync(processId.Value);
            return FindSessionDaemonProcessId(workspace, runtimeSession) is null;
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException
                or ArgumentException or InvalidOperationException)
        {
            return false;
        }
    }

    internal static bool IsSessionDaemonCommandLine(
        ReadOnlySpan<byte> commandLine,
        string runtimeSession) => TryParseSessionDaemonCommandLine(
            commandLine, out var parsedSession)
        && string.Equals(parsedSession, runtimeSession, StringComparison.Ordinal);

    internal static IReadOnlyList<PlaywrightDaemonSession> EnumerateSessionDaemons(
        string workspaceRoot)
    {
        if (!OperatingSystem.IsLinux()) return [];
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspaceRoot));
        var sessions = new List<PlaywrightDaemonSession>();
        foreach (var path in Directory.EnumerateDirectories("/proc"))
        {
            if (!int.TryParse(Path.GetFileName(path), out var processId)) continue;
            try
            {
                var commandLine = File.ReadAllBytes(Path.Combine(path, "cmdline"));
                if (!TryParseSessionDaemonCommandLine(commandLine, out var runtimeSession))
                    continue;
                var workingDirectory = new DirectoryInfo(
                    Path.Combine(path, "cwd")).ResolveLinkTarget(returnFinalTarget: true);
                if (workingDirectory is null
                    || !TryGetAgentWorkspace(root, workingDirectory.FullName, out var workspace))
                    continue;
                using var process = Process.GetProcessById(processId);
                sessions.Add(new PlaywrightDaemonSession(
                    processId,
                    workspace,
                    runtimeSession,
                    new DateTimeOffset(process.StartTime.ToUniversalTime())));
            }
            catch (Exception exception) when (
                exception is IOException or UnauthorizedAccessException
                    or ArgumentException or InvalidOperationException)
            {
                // Processes routinely exit while /proc is being enumerated.
            }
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
            await ExecTool.TerminateProcessGroupAsync(session.ProcessId);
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

    private static int? FindSessionDaemonProcessId(
        string workspace,
        string runtimeSession)
    {
        var expectedWorkingDirectory = Path.TrimEndingDirectorySeparator(
            Path.GetFullPath(workspace));
        return EnumerateSessionDaemons(Path.GetDirectoryName(expectedWorkingDirectory)!)
            .FirstOrDefault(candidate =>
                string.Equals(candidate.Workspace, expectedWorkingDirectory, StringComparison.Ordinal)
                && string.Equals(
                    candidate.RuntimeSession, runtimeSession, StringComparison.Ordinal))
            ?.ProcessId;
    }

    private static bool TryParseSessionDaemonCommandLine(
        ReadOnlySpan<byte> commandLine,
        out string runtimeSession)
    {
        runtimeSession = "";
        string[] arguments;
        try
        {
            arguments = new UTF8Encoding(false, true).GetString(commandLine)
                .Split('\0', StringSplitOptions.RemoveEmptyEntries);
        }
        catch (DecoderFallbackException)
        {
            return false;
        }
        if (arguments.Length < 3
            || !string.Equals(arguments[0], NodeExecutable, StringComparison.Ordinal)
            || !string.Equals(arguments[1], DaemonScript, StringComparison.Ordinal))
            return false;
        runtimeSession = arguments[2];
        return runtimeSession.Length > 0
               && arguments.Skip(3).All(argument => IsDaemonOption(argument));
    }

    private static bool IsDaemonOption(string value)
    {
        return value is "--headed" or "--mobile" or "--persistent" or "--extension"
               || value.StartsWith("--device=", StringComparison.Ordinal)
               || value.StartsWith("--browser=", StringComparison.Ordinal)
               || value.StartsWith("--profile=", StringComparison.Ordinal)
               || value.StartsWith("--config=", StringComparison.Ordinal)
               || value.StartsWith("--cdp=", StringComparison.Ordinal)
               || value.StartsWith("--endpoint=", StringComparison.Ordinal);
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

    private sealed record BoundedText(string Text, bool Truncated);
}

internal sealed class PlaywrightSessionManager : IAsyncDisposable
{
    internal const int MaximumSessionsPerConversation = 2;
    internal const int MaximumSessions = 8;
    internal static readonly TimeSpan IdleTimeout = TimeSpan.FromMinutes(PlaywrightPageTool.DefaultIdleMinutes);
    internal static readonly TimeSpan UnmanagedSessionLifetime = TimeSpan.FromHours(24);
    private static readonly TimeSpan SweepInterval = TimeSpan.FromMinutes(1);
    private const string ClosedSessionNote =
        "No browser session was open (never opened, closed, idle-expired or runtime restart), so it was opened at this URL. Earlier cookies, storage and tabs were not restored; use state_load if you saved them.";

    private readonly WorkspaceSettings _workspaces;
    private readonly TimeProvider _timeProvider;
    private readonly Func<string, Guid, PlaywrightPageTool.Arguments, CancellationToken,
        Task<PlaywrightPageResult>> _runner;
    private readonly Func<string, string, Task<bool>> _terminateSession;
    private readonly Func<IReadOnlyList<PlaywrightDaemonSession>> _listDaemonSessions;
    private readonly Func<PlaywrightDaemonSession, Task<bool>> _terminateDaemon;
    private readonly ILogger? _logger;
    private readonly Action<PlaywrightSessionClosed>? _sessionClosed;
    private readonly object _sync = new();
    private readonly Dictionary<SessionKey, SessionEntry> _sessions = [];
    private readonly CancellationTokenSource _shutdown = new();
    private readonly Task _sweeper;
    private bool _stopping;
    private int _activeOperations;
    private TaskCompletionSource? _operationsDrained;
    private Task? _disposeTask;

    internal PlaywrightSessionManager(
        WorkspaceSettings workspaces,
        TimeProvider? timeProvider = null,
        bool startSweeper = true,
        Func<string, Guid, PlaywrightPageTool.Arguments, CancellationToken,
            Task<PlaywrightPageResult>>? runner = null,
        Func<string, string, Task<bool>>? terminateSession = null,
        Func<IReadOnlyList<PlaywrightDaemonSession>>? listDaemonSessions = null,
        Func<PlaywrightDaemonSession, Task<bool>>? terminateDaemon = null,
        ILogger? logger = null,
        Action<PlaywrightSessionClosed>? sessionClosed = null)
    {
        _workspaces = workspaces;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _runner = runner ?? PlaywrightPageRunner.ExecuteAsync;
        _terminateSession = terminateSession
                            ?? PlaywrightPageRunner.TerminateSessionBestEffortAsync;
        _listDaemonSessions = listDaemonSessions
                              ?? (() => PlaywrightPageRunner.EnumerateSessionDaemons(
                                  _workspaces.RootPath));
        _terminateDaemon = terminateDaemon
                           ?? (session => PlaywrightPageRunner.TerminateDaemonBestEffortAsync(
                               session, _workspaces.RootPath));
        _logger = logger;
        _sessionClosed = sessionClosed;
        _sweeper = startSweeper ? SweepLoopAsync() : Task.CompletedTask;
    }

    internal async Task<PlaywrightPageResult> ExecuteAsync(
        Guid agentId,
        Guid conversationId,
        PlaywrightPageTool.Arguments arguments,
        CancellationToken cancellationToken)
    {
        using var operation = EnterOperation();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _shutdown.Token);
        cancellationToken = linked.Token;
        var key = new SessionKey(agentId, conversationId, arguments.Session ?? "");
        SessionEntry? entry;
        lock (_sync)
        {
            if (!_sessions.TryGetValue(key, out entry))
            {
                if (arguments.Action == "status")
                    return ClosedStatusResult(arguments);
                else if (arguments.Action != "close" && !StartsSession(arguments.Action))
                    return ResourceResult(arguments, "failed", MissingSessionError(arguments));
                else if (_sessions.Count >= MaximumSessions)
                    return ResourceResult(arguments, "resource_limit", $"The execution runtime already has {MaximumSessions} native browser sessions open. Close an idle session before retrying.");
                else if (_sessions.Keys.Count(candidate =>
                        candidate.AgentId == agentId
                        && candidate.ConversationId == conversationId)
                    >= MaximumSessionsPerConversation)
                    return ResourceResult(arguments, "resource_limit", $"This conversation already has {MaximumSessionsPerConversation} native browser sessions open. Close one before retrying.");
                else
                {
                    // Closing a previously untracked daemon owns the same key as
                    // opening it. Keep unconfirmed cleanup in normal bounded
                    // accounting; a separate temporary gate could close a newer
                    // open and then lose the failed cleanup's ownership.
                    entry = new SessionEntry(_timeProvider.GetUtcNow());
                    _sessions.Add(key, entry);
                }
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
            lock (_sync)
            {
                if (arguments.Action == "status" && !entry.Open)
                    return ClosedStatusResult(arguments);
                if (arguments.Action != "close" && !StartsSession(arguments.Action) && !entry.Open)
                    return ResourceResult(arguments, "failed", MissingSessionError(arguments));
                restoringClosedSession = arguments.Action == "state_load" && !entry.Open;
                navigatingClosedSession = arguments.Action is "goto" or "tab_new" && !entry.Open;
            }
            workspace = _workspaces.EnsureAgentWorkspace(agentId);
            runnerStarted = true;
            PlaywrightPageResult result;
            if (restoringClosedSession)
            {
                result = await _runner(workspace, conversationId,
                    new PlaywrightPageTool.Arguments("open", Session: arguments.Session),
                    cancellationToken);
                result = result.Status == "succeeded"
                    ? await _runner(workspace, conversationId, arguments, cancellationToken)
                    : result with { Action = "state_load" };
            }
            else if (navigatingClosedSession)
            {
                // goto/tab_new on a missing session has one meaning: show this URL. Opening
                // the session at that URL is exactly that page; the note discloses lost state.
                result = await _runner(workspace, conversationId,
                    new PlaywrightPageTool.Arguments("open", Url: arguments.Url, Session: arguments.Session),
                    cancellationToken);
                result = result with
                {
                    Action = arguments.Action,
                    Note = result.Status is "succeeded" or "output_limit_exceeded" ? ClosedSessionNote : null
                };
            }
            else
                result = await _runner(workspace, conversationId, arguments, cancellationToken);
            var opening = arguments.Action == "open" || navigatingClosedSession;
            var oversizedOpen = opening
                                && result.Status == "output_limit_exceeded";
            var cleanupRequired = (opening || restoringClosedSession)
                                      && result.Status != "succeeded"
                                      && !oversizedOpen
                                  || arguments.Action == "close"
                                      && result.Status != "succeeded";
            var cleanupClosed = cleanupRequired && await CloseSessionBestEffortAsync(
                    workspace, conversationId, arguments.Session);
            lock (_sync)
            {
                entry.LastUsed = _timeProvider.GetUtcNow();
                if (opening || restoringClosedSession)
                    entry.Open = result.Status == "succeeded" || oversizedOpen || !cleanupClosed;
                else if (arguments.Action == "close")
                    entry.Open = result.Status != "succeeded" && !cleanupClosed;
                if (result.Status == "succeeded" && arguments.IdleMinutes is { } idleMinutes)
                    entry.IdleLifetime = TimeSpan.FromMinutes(idleMinutes);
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
                    workspace!, conversationId, arguments.Session);
                lock (_sync) entry.Open = !interruptedClosed;
            }
            throw;
        }
        finally
        {
            var dispose = false;
            lock (_sync)
            {
                entry.Users--;
                if (!entry.Open && entry.Users == 0
                    && _sessions.TryGetValue(key, out var current)
                    && ReferenceEquals(current, entry))
                {
                    _sessions.Remove(key);
                    dispose = true;
                }
            }
            if (gateHeld) entry.Gate.Release();
            if (dispose) entry.Gate.Dispose();
        }
    }

    private async Task<bool> CloseSessionBestEffortAsync(
        string workspace,
        Guid conversationId,
        string? session,
        CancellationToken cancellationToken = default)
    {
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
                var workspace = _workspaces.EnsureAgentWorkspace(key.AgentId);
                var closed = await CloseSessionBestEffortAsync(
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
                    entry.Users--;
                    if (!entry.Open && entry.Users == 0
                        && _sessions.TryGetValue(key, out var current)
                        && ReferenceEquals(current, entry))
                        removed = _sessions.Remove(key);
                }
                if (gateHeld) entry.Gate.Release();
                if (removed) entry.Gate.Dispose();
            }
            if (closureConfirmed)
                ReportClosed(key, "idle");
        }
        await SweepUnmanagedSessionsAsync(now, cancellationToken);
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

        var excess = daemons.Count - terminated.Count - MaximumSessions;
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

    private async Task SweepLoopAsync()
    {
        using var timer = new PeriodicTimer(SweepInterval, _timeProvider);
        try
        {
            while (await timer.WaitForNextTickAsync(_shutdown.Token))
                await SweepIdleAsync(_timeProvider.GetUtcNow(), _shutdown.Token);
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
        // Includes queued users and cancellation cleanup, not merely the original runner task.
        await drained;
        SessionKey[] keys;
        lock (_sync) keys = _sessions.Keys.ToArray();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        foreach (var key in keys)
        {
            try
            {
                var workspace = _workspaces.EnsureAgentWorkspace(key.AgentId);
                if (!await CloseSessionBestEffortAsync(workspace, key.ConversationId,
                        string.IsNullOrEmpty(key.Session) ? null : key.Session, timeout.Token))
                    throw new InvalidOperationException("Browser session cleanup was not confirmed during runtime shutdown.");
                SessionEntry? removed;
                lock (_sync) _sessions.Remove(key, out removed);
                removed?.Gate.Dispose();
                ReportClosed(key, "runtime_shutdown");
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
            string.IsNullOrEmpty(key.Session) ? "default" : key.Session,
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

    private sealed class SessionEntry(DateTimeOffset lastUsed)
    {
        internal SemaphoreSlim Gate { get; } = new(1, 1);
        internal DateTimeOffset LastUsed { get; set; } = lastUsed;
        internal TimeSpan IdleLifetime { get; set; } = IdleTimeout;
        internal int Users { get; set; }
        internal bool Open { get; set; }
        internal bool IdleClosing { get; set; }
    }
}
