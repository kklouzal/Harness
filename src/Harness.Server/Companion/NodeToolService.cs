using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Npgsql;

/// <summary>Where one call goes, decided before policies run. Failure is a section 17.4 receipt.</summary>
// Book is the device list the route was resolved from, which dispatch reuses instead of reading it again.
internal sealed record NodeRoute(NodeTarget? Target, NodeReceipt? Failure, NodeArguments Arguments,
    IReadOnlyList<ToolPathAccess>? HarnessPaths = null, NodeCopyPlan? Copy = null, NodeBook? Book = null)
{
    internal bool RunsOnDevice => Target?.IsDevice == true || Copy is not null;
    /// <summary>The label a policy and a receipt name when a device is involved.</summary>
    internal string? DeviceLabel => Copy?.DeviceLabel ?? (Target?.IsDevice == true ? Target.Label : null);
    internal static NodeRoute Refused(NodeReceipt failure, NodeArguments arguments) => new(null, failure, arguments);
}

/// <summary>A parsed <c>node_copy</c>: two resolved nodes and their paths.</summary>
internal sealed record NodeCopyPlan(NodeTarget From, string FromPath, NodeTarget To, string ToPath, string? ExpectedSha256)
{
    internal string? DeviceLabel => From.IsDevice ? From.Label : To.IsDevice ? To.Label : null;
}

/// <summary>What a device-targeted tool needs from the parsed call and its run.</summary>
internal sealed record NodeToolRequest(
    string ToolName,
    string ArgumentsJson,
    Guid ExecutionId,
    string? Command,
    bool Background,
    int? TimeoutSeconds,
    bool SteerOnComplete,
    ExecInteractiveTool.Arguments? Interactive,
    FileTools.ReadFileArguments? ReadFile,
    FileTools.EditFileArguments? EditFile,
    FileTools.CreateFileArguments? CreateFile,
    FileTools.ListFileArguments? FileList,
    FileTools.SearchFileArguments? FileSearch,
    Guid AgentId,
    string Workspace,
    ExecRootDescriptor? ProjectRoot,
    bool SupportsImages,
    bool SupportsVideos,
    bool SupportsAudio,
    EffectiveMediaLimits Limits,
    Func<string, bool>? HiddenPath,
    // The owner's runtime settings, for a call that names no timeout.
    int DefaultForegroundSeconds = RuntimeSettingsDefaults.DefaultForegroundExecTimeoutSeconds,
    int DefaultBackgroundSeconds = RuntimeSettingsDefaults.DefaultBackgroundExecTimeoutSeconds,
    MediaMemoryLeases? MediaLeases = null,
    int MaxOutputBytes = ExecTool.MaxOutputBytes,
    // A foreground command's way to the background.
    IHeldCall? Held = null,
    // The turn ends to wait for a background command (BackgroundStart).
    bool Yields = false);

internal sealed record NodeToolOutcome(HarnessToolResult Result, string? Error)
{
    /// <summary>A foreground command's result, stored as a Harness command's is: the transcript shows its output and exit code.</summary>
    internal ExecTool.ExecResult? Exec { get; init; }
    internal static NodeToolOutcome Failed(NodeReceipt receipt) => new(new(receipt.Content(), false), receipt.Error);
    internal static NodeToolOutcome Succeeded(string content) => new(new(content, true), null);
}

internal sealed class NodeToolOptions
{
    /// <summary>How long a foreground call waits for a lost device before reporting an unknown outcome.</summary>
    internal TimeSpan ReconnectGrace { get; init; } = TimeSpan.FromSeconds(10);
    /// <summary>How long a background job waits for its device to return before it is reported interrupted.</summary>
    internal TimeSpan BackgroundReconnectGrace { get; init; } = TimeSpan.FromSeconds(60);
    internal TimeSpan PollInterval { get; init; } = TimeSpan.FromMilliseconds(500);
    internal TimeSpan DesktopKeepalive { get; init; } = TimeSpan.FromSeconds(CompanionProtocol.DesktopKeepaliveSeconds);
    /// <summary>
    /// How long an agent must not have used a desktop before another agent of its conversation takes it over. Longer than
    /// most models take between looking and acting; one that took longer is told to look again.
    /// </summary>
    internal TimeSpan DesktopTurnIdle { get; init; } = TimeSpan.FromSeconds(30);
    /// <summary>How long a call waits for that. A waiting call costs no model call, a refused one does.</summary>
    internal TimeSpan DesktopTurnWait { get; init; } = TimeSpan.FromSeconds(120);
}

/// <summary>
/// Device tools (specification sections 14 to 17): shared services. Everything for one run lives in
/// its <see cref="NodeRunSession"/>, so desktop ownership and terminals end with the run.
/// </summary>
internal sealed class NodeToolService(
    ICompanionDeviceRouter router,
    IDeviceCallJournal journal,
    INodeBookSource books,
    IConfiguration configuration,
    WorkspaceSettings workspaces,
    TimeProvider time,
    MediaAdmission media,
    DeviceJobSupervisor? jobs = null,
    NodeToolOptions? options = null,
    DeviceConfirmationService? confirmations = null)
{
    internal ICompanionDeviceRouter Router { get; } = router;
    internal DeviceCallRunner Calls { get; } = new(router, journal, time);
    internal DesktopTurns Desktops { get; } = new(time);
    internal INodeBookSource Books { get; } = books;
    internal TimeProvider Time { get; } = time;
    internal NodeToolOptions Options { get; } = options ?? new();
    internal DeviceJobSupervisor? Jobs { get; } = jobs;
    internal MediaAdmission Media { get; } = media;
    /// <summary>Asks the owner before a call the device protections hold back; without it such a call is refused.</summary>
    internal DeviceConfirmationService? Confirmations { get; } = confirmations;
    internal string ConnectionString { get; } = configuration.GetConnectionString("Postgres")
        ?? throw new InvalidOperationException("Required PostgreSQL connection string is missing.");

    /// <summary>A private scratch directory for one call, outside every agent root; the caller deletes it.</summary>
    internal string NewScratchDirectory(Guid ownerUserId)
    {
        var directory = Path.Combine(workspaces.EnsureOwner(ownerUserId).RootPath, MediaStorage.RootDirectory, "transfers", Guid.NewGuid().ToString("D"));
        Directory.CreateDirectory(directory);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return directory;
    }

    internal NodeRunSession OpenRun(RunWorker.RunClaim claim) => new(this, claim);
}

/// <summary>Routing and execution of device tools for one claimed run.</summary>
internal sealed partial class NodeRunSession(NodeToolService service, RunWorker.RunClaim claim) : IAsyncDisposable
{
    private readonly ConcurrentDictionary<Guid, DeviceDesktop> _desktops = new();
    private readonly ConcurrentDictionary<Guid, InteractiveDeviceSession> _terminals = new();
    private readonly ConcurrentDictionary<string, ActiveRecording> _recordings = new(StringComparer.Ordinal);
    private CompanionOrigin? _origin;
    private readonly ConcurrentDictionary<Guid, int> _steps = new();

    private NodeToolService Service => service;
    private RunWorker.RunClaim Claim => claim;
    private ICompanionDeviceRouter Router => service.Router;
    // The conversation of the main agent this run works for, itself or as its subagent.
    private Guid TeamConversation => claim.TeamConversationId ?? claim.ConversationId;

    /// <summary>
    /// Resolves a call's target. A conversation on Harness with no node argument reads nothing here,
    /// so an ordinary tool call costs what it always did.
    /// </summary>
    internal static async Task<NodeRoute> Route(NodeRunSession? session, RunWorker.RunClaim claim, string toolName, string argumentsJson,
        NodeArguments arguments, Guid? interactiveSessionId, CancellationToken cancellationToken)
    {
        if (session is not null && interactiveSessionId is { } terminal && session._terminals.TryGetValue(terminal, out var open))
            return new(open.Target, null, arguments);
        var deviceOnly = NodeTools.DeviceOnly.Contains(toolName);
        if (!deviceOnly && arguments.Node is null && claim.CommandNodeId is null || NamesSavedOutput(toolName, argumentsJson, arguments.Node))
            return HarnessRoute(arguments);
        if (session is null)
        {
            NodeReceipt refusal = deviceOnly ? NodeReceipts.Required(toolName, [NodeTarget.HarnessName])
                : arguments.Node is { } named && !string.Equals(named, NodeTarget.HarnessName, StringComparison.OrdinalIgnoreCase)
                    ? NodeReceipts.Unknown(named, [NodeTarget.HarnessName], [])
                : claim.DefaultNodeId is not null ? NodeReceipts.RegistrationRemoved(claim.DefaultNodeId.Value.ToString("D"), [NodeTarget.HarnessName])
                : NodeReceipts.Required(toolName, [NodeTarget.HarnessName]);
            return arguments.Node is not null && refusal.Code == NodeErrors.NodeRequired ? HarnessRoute(arguments) : NodeRoute.Refused(refusal, arguments);
        }
        var book = await session.Service.Books.ReadAsync(claim.OwnerUserId, cancellationToken);
        if (toolName == NodeTools.CopyName) return session.RouteCopy(argumentsJson, book);
        var requested = arguments.Node;
        if (deviceOnly)
        {
            if (!TryReadDeviceNode(argumentsJson, out requested, out var parseError))
                return NodeRoute.Refused(NodeReceipts.Refusal(NodeTarget.HarnessName, CompanionProtocol.Errors.InvalidParams, parseError!,
                    session.Available(book)), arguments);
        }
        var resolved = session.Resolve(requested, book, deviceOnly);
        if (resolved.Failure is { } failure) return NodeRoute.Refused(failure, arguments);
        if (resolved.Target is { IsDevice: false })
            return deviceOnly
                ? NodeRoute.Refused(NodeReceipts.Required(toolName, session.Available(book)), arguments)
                : HarnessRoute(arguments);
        return new(resolved.Target, null, arguments, Book: book);
    }

    // Harness keeps the rest of a long result among the agent's own files, a device's too, and the result names only its path:
    // read by that path it is found, whatever the conversation's node is. Only one call's folder, whose IDs come from that result:
    // a conversation held to one device may not look through what others saved. A device named in the call is asked as always.
    [GeneratedRegex(@"^/\.harness/(?:(?:exec|mcp)-output/[0-9a-f]{32}|exec-jobs/[0-9a-f-]{36}/[0-9a-f-]{36})(?:/|\z)", RegexOptions.CultureInvariant)]
    private static partial Regex SavedOutput();

    private static bool NamesSavedOutput(string toolName, string argumentsJson, string? node)
    {
        if (toolName is not (FileTools.ReadName or FileTools.SearchName)
            || node is not null && !string.Equals(node, NodeTarget.HarnessName, StringComparison.OrdinalIgnoreCase)) return false;
        try
        {
            using var document = JsonDocument.Parse(argumentsJson);
            return document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("path", out var value) && value.ValueKind == JsonValueKind.String
                && value.GetString() is { Length: > 0 } path && path[0] != '/' && !path.Contains('\0')
                && SavedOutput().IsMatch(Path.GetFullPath(path, "/"));
        }
        // The tool's own parser reports what is wrong with them.
        catch (Exception exception) when (exception is JsonException or InvalidOperationException) { return false; }
    }

    // Harness's Bash at the workspace root is unchanged, so shell and cwd have no meaning there.
    private static NodeRoute HarnessRoute(NodeArguments arguments) =>
        arguments.Shell is not null || arguments.Cwd is not null
            ? NodeRoute.Refused(NodeReceipts.Refusal(NodeTarget.HarnessName, CompanionProtocol.Errors.InvalidParams,
                "shell and cwd apply only on a device; nothing was run. On Harness, commands run in Bash at the workspace root. To run it on a device, name the device with node.", [NodeTarget.HarnessName]), arguments)
            : new(NodeTarget.Harness, null, arguments);

    private static bool TryReadDeviceNode(string argumentsJson, out string? node, out string? error)
    {
        node = null;
        error = null;
        try
        {
            using var document = JsonDocument.Parse(argumentsJson);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                error = "Tool arguments must be a JSON object; nothing was run.";
                return false;
            }
            if (!document.RootElement.TryGetProperty(NodeTools.NodeProperty, out var value) || value.ValueKind == JsonValueKind.Null) return true;
            if (value.ValueKind != JsonValueKind.String || value.GetString() is not { Length: > 0 } text)
            {
                error = "Argument 'node' must be a nonempty string; nothing was run.";
                return false;
            }
            node = text;
            return true;
        }
        catch (JsonException)
        {
            error = "Tool arguments are not valid JSON; nothing was run.";
            return false;
        }
    }

    private NodeRoute RouteCopy(string argumentsJson, NodeBook book)
    {
        var available = Available(book);
        NodeRoute Refuse(string message) => NodeRoute.Refused(
            NodeReceipts.Refusal(NodeTarget.HarnessName, CompanionProtocol.Errors.InvalidParams, message, available), NodeArguments.None);
        NodeCopyArguments? copy;
        try { copy = JsonSerializer.Deserialize<NodeCopyArguments>(argumentsJson, NodeToolJson.Strict); }
        catch (JsonException exception) { return Refuse($"node_copy arguments are invalid: {TextBounds.BoundDiagnostic(exception.Message, 300)}. Nothing was copied."); }
        if (copy?.FromPath is not { Length: > 0 } || copy.ToPath is not { Length: > 0 })
            return Refuse("node_copy needs from_path and to_path. Nothing was copied.");
        if (copy.ExpectedSha256 is { } digest && (digest.Length != 64 || !digest.All(char.IsAsciiHexDigitLower)))
            return Refuse("node_copy expected_sha256 must be 64 lowercase hex characters. Nothing was copied.");
        // A fixed conversation moves files only between its node and Harness, whose storage holds the conversation.
        NodeResolution ResolveSide(string? name)
        {
            if (name is null || claim.NodeScope == NodeScopes.Fixed && string.Equals(name, NodeTarget.HarnessName, StringComparison.OrdinalIgnoreCase))
                return new(NodeTarget.Harness, null);
            return Resolve(name, book);
        }
        var to = ResolveSide(copy.ToNode);
        // An unnamed source is the conversation's default; in a project, whose worktree is on Harness, the other side of the copy.
        var from = copy.FromNode is not null ? ResolveSide(copy.FromNode)
            : Resolve(null, book, deviceTool: to.Target is { IsDevice: false });
        if (from.Failure is { } fromFailure) return NodeRoute.Refused(fromFailure, NodeArguments.None);
        if (to.Failure is { } toFailure) return NodeRoute.Refused(toFailure, NodeArguments.None);
        if (from.Target!.DeviceId == to.Target!.DeviceId)
            return Refuse("node_copy moves a file between two different nodes; on one node, use exec or the file tools. Nothing was copied.");
        var paths = new List<ToolPathAccess>();
        if (!from.Target.IsDevice) paths.Add(new(copy.FromPath, PathAccess.Read));
        if (!to.Target.IsDevice) paths.Add(new(copy.ToPath, copy.ExpectedSha256 is null ? PathAccess.Write : PathAccess.ReadWrite));
        return new(null, null, NodeArguments.None, paths, new(from.Target, copy.FromPath, to.Target, copy.ToPath, copy.ExpectedSha256), book);
    }

    /// <summary>Dispatches one device-targeted call. Device failures come back as receipts; only cancellation throws.</summary>
    internal async Task<NodeToolOutcome> ExecuteAsync(NodeRoute route, NodeToolRequest request, CancellationToken cancellationToken)
    {
        // Only an open terminal's route was not resolved from a book.
        var book = route.Book ?? await Service.Books.ReadAsync(claim.OwnerUserId, cancellationToken);
        if (route.Copy is { } copy)
        {
            // A copy onto a device is a write there: its destination is checked, with that device's state, before any transfer.
            if (copy.To.IsDevice)
            {
                if (Preflight(copy.To, book, "artifact") is { } offline) return NodeToolOutcome.Failed(offline);
                var (held, checkedRoute, _) = await ConfirmAsync(copy.To, route, request, book, cancellationToken);
                if (held is not null) return held;
                copy = checkedRoute.Copy!;
            }
            return await CopyAsync(copy, book, request, cancellationToken);
        }
        var target = route.Target ?? throw new InvalidOperationException("A device tool has no resolved device.");
        if (Preflight(target, book, CapabilityFor(request.ToolName)) is { } refused) return NodeToolOutcome.Failed(refused);
        // The device protections decide after routing and the policy chain, before anything is journaled or sent; dispatch
        // then uses the directory, shell and paths they classified.
        var (confirmation, classifiedRoute, classifiedRequest) = await ConfirmAsync(target, route, request, book, cancellationToken);
        if (confirmation is not null) return confirmation;
        (route, request) = (classifiedRoute, classifiedRequest);
        try
        {
            return await DispatchAsync(target, route, request, book, cancellationToken);
        }
        catch (Exception exception) when (exception is ProviderProtocolException or System.Text.Json.JsonException or FormatException)
        {
            // A device's answer that cannot be read says nothing about what it did.
            return NodeToolOutcome.Failed(NodeReceipts.Unknown(target.Label, request.ToolName, Available(book)));
        }
    }

    private Task<NodeToolOutcome> DispatchAsync(NodeTarget target, NodeRoute route, NodeToolRequest request, NodeBook book, CancellationToken cancellationToken) =>
        request.ToolName switch
        {
            ExecTool.Name when request.Background => ExecBackgroundAsync(target, route.Arguments, request, book, cancellationToken),
            ExecTool.Name => ExecForegroundAsync(target, route.Arguments, request, book, cancellationToken),
            ExecInteractiveTool.Name => InteractiveAsync(target, route.Arguments, request, book, cancellationToken),
            FileTools.ReadName => FileReadAsync(target, request, book, cancellationToken),
            FileTools.ListName => FileListAsync(target, request, book, cancellationToken),
            FileTools.SearchName => FileSearchAsync(target, request, book, cancellationToken),
            FileTools.EditName => FileEditAsync(target, request, book, cancellationToken),
            FileTools.CreateName => FileCreateAsync(target, request, book, cancellationToken),
            NodeTools.DesktopViewName => AtDesktopAsync(target, book, () => DesktopViewAsync(target, request, book, cancellationToken), cancellationToken),
            NodeTools.DesktopActName => MustLookAgain(target, book) is { } stale ? Task.FromResult(stale)
                : AtDesktopAsync(target, book, () => DesktopActAsync(target, request, book, cancellationToken), cancellationToken),
            NodeTools.DesktopRecordName => DesktopRecordAsync(target, request, book, cancellationToken),
            _ => throw new InvalidOperationException($"{request.ToolName} has no device implementation.")
        };

    private static string CapabilityFor(string tool) => tool switch
    {
        ExecTool.Name => "process",
        ExecInteractiveTool.Name => "pty",
        NodeTools.DesktopViewName or NodeTools.DesktopActName => "desktop",
        NodeTools.DesktopRecordName => "recording",
        _ => "file"
    };

    // Status from the live session and the device row. The device still answers for itself, and its
    // answer is the authority: this only saves a round trip that cannot succeed.
    private NodeReceipt? Preflight(NodeTarget target, NodeBook book, string? capability)
    {
        var device = target.DeviceId!.Value;
        var entry = book.Find(device);
        var available = Available(book);
        if (entry is null || entry.Removed) return NodeReceipts.RegistrationRemoved(target.Label, available);
        var presence = Router.GetPresence(device);
        if (presence is null) return NodeReceipts.Offline(target.Label, entry.LastSeenAt, Service.Time.GetUtcNow(), available);
        // The book is this run's owner's; the session's owner came from its own authentication. Both must agree.
        if (presence.OwnerUserId != claim.OwnerUserId) return NodeReceipts.RegistrationRemoved(target.Label, available);
        if (Router.IsFenced(device)) return NodeReceipts.AccountDisabled(target.Label, available);
        if (presence.AgentStopped) return NodeReceipts.Stopped(target.Label, available);
        if (entry.Updating) return NodeReceipts.Updating(target.Label, entry.LastSeenAt, available);
        if (capability is not null && !Router.HasCapability(device, capability))
            return NodeReceipts.CapabilityMissing(target.Label, capability, available);
        return null;
    }

    private NodeResolution Resolve(string? requested, NodeBook book, bool deviceTool = false) =>
        NodeResolver.Resolve(requested, claim.DefaultNodeId, claim.NodeScope, book, Reachable, deviceTool);

    private IReadOnlyList<string> Available(NodeBook book) => NodeResolver.AvailableNodes(claim.DefaultNodeId, claim.NodeScope, book, Reachable);

    // What Preflight refuses for the device itself, whatever the tool.
    private bool Reachable(NodeBookEntry device) => !device.Updating && !Router.IsFenced(device.Id)
        && Router.GetPresence(device.Id) is { AgentStopped: false } presence && presence.OwnerUserId == claim.OwnerUserId;

    private async Task<CompanionOrigin> OriginAsync(CancellationToken cancellationToken)
    {
        if (_origin is { } known) return known;
        await using var scope = await OwnerDb.ScopeAsync(Service.ConnectionString, claim.OwnerUserId, cancellationToken);
        var connection = scope.Connection;
        await using var command = new NpgsqlCommand("""
            SELECT a.name, c.title FROM conversations c JOIN agents a ON a.id=c.agent_id AND a.owner_user_id=c.owner_user_id
            WHERE c.id=@conversation AND c.owner_user_id=@owner;
            """, connection);
        command.Parameters.AddWithValue("conversation", claim.ConversationId);
        command.Parameters.AddWithValue("owner", claim.OwnerUserId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return _origin = await reader.ReadAsync(cancellationToken)
            ? new(reader.GetString(0), reader.GetString(1))
            : new CompanionOrigin(null, null);
    }

    private Task<CompanionCallOutcome> CallAsync(NodeTarget target, string method, object? parameters, Guid executionId, TimeSpan? timeout,
        CancellationToken cancellationToken) =>
        CallAtStepAsync(target, method, parameters, executionId, NextStep(executionId), timeout, cancellationToken);

    private int NextStep(Guid executionId) => _steps.AddOrUpdate(executionId, 0, static (_, step) => step + 1);

    private async Task<CompanionCallOutcome> CallAtStepAsync(NodeTarget target, string method, object? parameters, Guid executionId, int step, TimeSpan? timeout,
        CancellationToken cancellationToken)
    {
        // Guid.Empty marks a read that is not journaled. An effect under it would get the same call identity in every run, and the
        // journal would refuse all but the first as a conflict.
        if (executionId == Guid.Empty && CompanionProtocol.EffectfulMethods.Contains(method))
            throw new InvalidOperationException($"The effectful device call {method} needs its tool execution's identity.");
        var origin = await OriginAsync(cancellationToken);
        return await Service.Calls.CallAsync(claim.OwnerUserId, target.DeviceId!.Value, new CompanionCall(method, parameters, timeout, claim.Id, origin), executionId, step, cancellationToken);
    }

    // Harness never treats a transport hiccup as "did not run" for an effect: the router and the
    // device's own may_have_executed say which it was.
    private NodeReceipt ToReceipt(NodeTarget target, CompanionCallOutcome outcome, NodeBook book, string what)
    {
        var entry = book.Find(target.DeviceId!.Value);
        var available = Available(book);
        var code = outcome.Error?.Code;
        if (code == NodeErrors.DeviceOffline) return NodeReceipts.Offline(target.Label, entry?.LastSeenAt, Service.Time.GetUtcNow(), available);
        if (outcome.Status == "cancelled")
            return new(NodeReceipts.DeviceError, CompanionProtocol.Errors.Cancelled, target.Label,
                JsonValue.Create(outcome.Error?.MayHaveExecuted == true ? "unknown" : (object)false)!, false, null, available,
                $"{what} on {target.Label} was cancelled. Earlier effects are not undone.");
        if (outcome.Status == "unknown" || code == CompanionProtocol.Errors.OutcomeUnknown)
            return outcome.Error?.MayHaveExecuted == false
                ? NodeReceipts.Offline(target.Label, entry?.LastSeenAt, Service.Time.GetUtcNow(), available)
                : NodeReceipts.Unknown(target.Label, what, available, entry?.LastSeenAt);
        return NodeReceipts.FromDevice(target.Label, outcome.Error
            ?? new CompanionErrorBody(CompanionProtocol.Errors.OutcomeUnknown, "The device returned no result.", true, false), available, entry?.LastSeenAt);
    }

    // An absolute path passes through; a relative one is under this conversation's node directory.
    private async Task<string> DevicePathAsync(NodeTarget target, string path, CancellationToken cancellationToken)
    {
        if (DevicePaths.IsAbsolute(path)) return path;
        var presence = Router.GetPresence(target.DeviceId!.Value);
        var directory = await WorkingDirectoryAsync(target, cancellationToken) ?? presence?.Home;
        if (string.IsNullOrEmpty(directory)) return path;
        return DevicePaths.Combine(presence?.Os, directory, path);
    }

    private async Task<string?> WorkingDirectoryAsync(NodeTarget target, CancellationToken cancellationToken)
    {
        await using var scope = await OwnerDb.ScopeAsync(Service.ConnectionString, claim.OwnerUserId, cancellationToken);
        var connection = scope.Connection;
        await using var command = new NpgsqlCommand("""
            SELECT working_directory FROM conversation_node_state
            WHERE conversation_id=@conversation AND device_id=@device AND owner_user_id=@owner;
            """, connection);
        command.Parameters.AddWithValue("conversation", claim.ConversationId);
        command.Parameters.AddWithValue("device", target.DeviceId!.Value);
        command.Parameters.AddWithValue("owner", claim.OwnerUserId);
        return await command.ExecuteScalarAsync(cancellationToken) as string;
    }

    private async Task SaveWorkingDirectoryAsync(NodeTarget target, string directory, CancellationToken cancellationToken)
    {
        await using var scope = await OwnerDb.ScopeAsync(Service.ConnectionString, claim.OwnerUserId, cancellationToken);
        var connection = scope.Connection;
        await using var command = new NpgsqlCommand("""
            INSERT INTO conversation_node_state (conversation_id, device_id, owner_user_id, working_directory)
            VALUES (@conversation, @device, @owner, @directory)
            ON CONFLICT (conversation_id, device_id) DO UPDATE
                SET working_directory=EXCLUDED.working_directory, updated_at=clock_timestamp();
            """, connection);
        command.Parameters.AddWithValue("conversation", claim.ConversationId);
        command.Parameters.AddWithValue("device", target.DeviceId!.Value);
        command.Parameters.AddWithValue("owner", claim.OwnerUserId);
        command.Parameters.AddWithValue("directory", directory);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>The status notice for this run; null when it has no node tools.</summary>
    internal async Task<string?> FrameContentAsync(bool modelSeesImages, bool modelSeesVideo, CancellationToken cancellationToken)
    {
        await using (var scope = await OwnerDb.ScopeAsync(Service.ConnectionString, claim.OwnerUserId, cancellationToken))
            if (!await NodeSelectionStore.HasNodeToolsAsync(scope.Connection, scope.Transaction, claim.OwnerUserId, claim.DefaultNodeId, claim.NodeScope, cancellationToken))
                return null;
        var book = await Service.Books.ReadAsync(claim.OwnerUserId, cancellationToken);
        var defaultEntry = claim.DefaultNodeId is { } selected ? book.Find(selected) : null;
        var lines = new List<NodeFrames.NodeLine>();
        if (claim.NodeScope != NodeScopes.Fixed)
            lines.Add(new(NodeTarget.HarnessName, true, false, false, null, [], false, null));
        NodeBookEntry[] devices = NodeScopes.OneDevice(claim.NodeScope) ? (defaultEntry is { Removed: false } ? [defaultEntry] : []) : [.. book.Active];
        IReadOnlyDictionary<Guid, IReadOnlyList<string>> folders;
        await using (var scope = await OwnerDb.ScopeAsync(Service.ConnectionString, claim.OwnerUserId, cancellationToken))
            folders = await DeviceApprovedFolders.ForDevicesAsync(scope.Connection, claim.OwnerUserId, [.. devices.Select(device => device.Id)], cancellationToken);
        foreach (var device in devices)
        {
            var presence = Router.GetPresence(device.Id);
            lines.Add(new(device.Label, presence is not null, presence?.AgentStopped ?? false, device.Updating, presence?.Os,
                presence?.Shells.Select(shell => shell.Name).ToArray() ?? [], presence?.Desktop.Ready ?? false, device.LastSeenAt,
                folders.GetValueOrDefault(device.Id) ?? []));
        }
        return NodeFrames.Content(true, claim.DefaultNodeId is null ? null : defaultEntry?.Label ?? claim.DefaultNodeId.Value.ToString("D"),
            defaultEntry is { Removed: true } || claim.DefaultNodeId is not null && defaultEntry is null, claim.NodeScope, lines, modelSeesImages, modelSeesVideo);
    }

    /// <summary>
    /// Ends desktop ownership, recordings and terminals with the run. A terminal this cannot reach in time is the
    /// supervisor's, from its row, while the device is connected, and the device's own once it is not (12.3).
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(CompanionProtocol.ShutdownDeadlineSeconds));
        foreach (var recording in _recordings.Values.Where(recording => recording.Saved is null))
        {
            try
            {
                await Router.CallAsync(recording.DeviceId, new CompanionCall(CompanionProtocol.Methods.RecordingStop,
                    new CompanionRecordingParams(recording.Id), RunId: claim.Id), deadline.Token);
            }
            catch (OperationCanceledException) { break; }
        }
        // Not while the server stops: that would report as closed what was interrupted (12.3 ends it either way).
        foreach (var terminal in Service.Jobs?.HostStopping == true ? Enumerable.Empty<InteractiveDeviceSession>() : _terminals.Values)
        {
            try
            {
                await Router.CallAsync(terminal.Target.DeviceId!.Value, new CompanionCall(CompanionProtocol.Methods.ProcessCancel,
                    new CompanionJobParams(terminal.JobId), RunId: claim.Id, Origin: _origin), deadline.Token);
            }
            catch (OperationCanceledException) { break; }
        }
        foreach (var device in _desktops.Keys.ToArray()) await ReleaseDesktopAsync(device, deadline.Token);
        Service.Desktops.Leave(this);
    }

    private static JsonObject WithNode(object payload, string node)
    {
        var json = JsonSerializer.SerializeToNode(payload, ModelInputJson.Options)!.AsObject();
        json["node"] = node;
        return json;
    }
}

internal sealed record NodeCopyArguments(
    [property: System.Text.Json.Serialization.JsonPropertyName("from_node")] string? FromNode,
    [property: System.Text.Json.Serialization.JsonPropertyName("from_path")] string? FromPath,
    [property: System.Text.Json.Serialization.JsonPropertyName("to_node")] string? ToNode,
    [property: System.Text.Json.Serialization.JsonPropertyName("to_path")] string? ToPath,
    [property: System.Text.Json.Serialization.JsonPropertyName("expected_sha256")] string? ExpectedSha256);

internal static class NodeToolJson
{
    internal static readonly JsonSerializerOptions Strict = new()
    {
        UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow,
        NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.Strict,
        RespectNullableAnnotations = false
    };
}

/// <summary>Paths on a device: its OS decides absoluteness and separators, not the server's.</summary>
internal static class DevicePaths
{
    internal static bool IsAbsolute(string path) =>
        path.StartsWith('/') || path.StartsWith('\\')
        || path.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] is '/' or '\\';

    internal static string Combine(string? os, string directory, string relative)
    {
        var separator = string.Equals(os, "windows", StringComparison.OrdinalIgnoreCase) ? '\\' : '/';
        return directory.TrimEnd('/', '\\') + separator + relative;
    }

    /// <summary>The last component, for naming a local copy. Never used to reach anything on Harness.</summary>
    internal static string BaseName(string path)
    {
        var trimmed = path.TrimEnd('/', '\\');
        var name = trimmed[(trimmed.LastIndexOfAny(['/', '\\']) + 1)..];
        return name.Length is 0 or > 200 || name is "." or ".." || name.Any(char.IsControl) ? "file" : name;
    }
}
