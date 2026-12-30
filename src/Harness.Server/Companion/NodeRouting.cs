using System.Text.Json;
using System.Text.Json.Nodes;
using Npgsql;

/// <summary>The run snapshot's <c>runs.node_scope</c> values (companion specification 17.2).</summary>
internal static class NodeScopes
{
    /// <summary>The model may name Harness or any active device.</summary>
    internal const string AnyDevice = "any_device";

    /// <summary>Bindings and cron jobs: every node-capable tool runs on the one selected node.</summary>
    internal const string Fixed = "fixed";

    /// <summary>
    /// A coding conversation: a command or file tool that names no node runs on Harness, in the worktree, and the selected
    /// device is the one the device-only tools use. The model may name any active device.
    /// </summary>
    internal const string Project = "project";

    /// <summary>A coding conversation of a channel binding restricted to its node: Harness and that device, no other.</summary>
    internal const string ProjectFixed = "project_fixed";

    internal static bool InProject(string scope) => scope is Project or ProjectFixed;

    /// <summary>Whether the selected device is the only one the run may use, or learn of.</summary>
    internal static bool OneDevice(string scope) => scope is Fixed or ProjectFixed;
}

/// <summary>Model-facing node failure codes that are not on the device wire.</summary>
internal static class NodeErrors
{
    internal const string NodeNotPermitted = "node_not_permitted";
    internal const string NodeRequired = "node_required";
    internal const string NodeUnknown = "node_unknown";
    internal const string AccountDisabled = "account_disabled";
    internal const string DeviceOffline = "device_offline";
    internal const string ModelLacksModality = "model_lacks_modality";
    internal const string MediaUnusableAfterCompression = "media_unusable_after_compression";
    internal const string MediaOverCeiling = "media_over_ceiling";
    internal const string MediaBusy = "media_busy";
    // Device protections (docs/design/device-protections.md): a call that needed the user's confirmation and did not get it.
    internal const string ConfirmationDeclined = "confirmation_declined";
    internal const string ConfirmationExpired = "confirmation_expired";
    internal const string ConfirmationUnavailable = "confirmation_unavailable";
    internal const string ConfirmationLimit = "confirmation_limit";
}

/// <summary>A tool call's resolved target: Harness when <see cref="DeviceId"/> is null.</summary>
internal sealed record NodeTarget(Guid? DeviceId, string Label)
{
    internal const string HarnessName = "harness";
    internal static readonly NodeTarget Harness = new(null, HarnessName);
    internal bool IsDevice => DeviceId is not null;
}

/// <summary>What the optional node arguments of a call said, split off before its own parser runs.</summary>
/// <param name="Directory">
/// The directory the device protections classified a command in (with <see cref="Cwd"/> and <see cref="Shell"/> then resolved
/// too): dispatch runs it there instead of resolving again, so what the owner approved is what runs.
/// </param>
internal sealed record NodeArguments(string? Node, string? Shell, string? Cwd, string? Directory = null)
{
    internal static readonly NodeArguments None = new(null, null, null);
}

/// <summary>One device as routing sees it. Labels come from all devices, so a revoked selection still has one.</summary>
internal sealed record NodeBookEntry(Guid Id, string Label, string State, DateTimeOffset? LastSeenAt, string? UpdateState)
{
    internal bool Removed => State != "active";
    internal bool Updating => UpdateState is "draining" or "applying";
}

/// <summary>A point-in-time list of the owner's devices; pending setups never appear.</summary>
internal sealed record NodeBook(IReadOnlyList<NodeBookEntry> Devices)
{
    internal static readonly NodeBook Empty = new([]);

    internal NodeBookEntry? Find(Guid id) => Devices.FirstOrDefault(device => device.Id == id);

    // An exact label wins over a case-insensitive one, and an ambiguous name names nothing, so a typo
    // can never land on another computer. A device ID also works, for a label the model saw earlier.
    internal NodeBookEntry? FindByName(string name)
    {
        if (Guid.TryParse(name, out var id)) return Find(id);
        // A removed device keeps its row, and a computer enrolled again keeps its hostname, so a tombstone
        // must not make the live device's name ambiguous. It answers only when no live device does.
        return Match(Active.ToArray(), name) ?? Match(Devices, name);
    }

    private static NodeBookEntry? Match(IReadOnlyCollection<NodeBookEntry> devices, string name)
    {
        var exact = devices.Where(device => string.Equals(device.Label, name, StringComparison.Ordinal)).ToArray();
        if (exact.Length == 1) return exact[0];
        if (exact.Length > 1) return null;
        var loose = devices.Where(device => string.Equals(device.Label, name, StringComparison.OrdinalIgnoreCase)).ToArray();
        return loose.Length == 1 ? loose[0] : null;
    }

    internal IEnumerable<NodeBookEntry> Active => Devices.Where(device => !device.Removed);
}

/// <summary>The resolved target or the section 17.4 receipt explaining why there is none.</summary>
internal sealed record NodeResolution(NodeTarget? Target, NodeReceipt? Failure);

/// <summary>
/// Which node a call runs on (specification 17.2). A pure function of the argument, the run's snapshot
/// and the device list, so the rules can be tested without a database or a connection.
/// </summary>
internal static class NodeResolver
{
    /// <param name="requested">The explicit <c>node</c> argument, or null.</param>
    /// <param name="defaultNodeId">The run's snapshot; null is Harness.</param>
    /// <param name="scope">The run's <see cref="NodeScopes"/> value.</param>
    /// <param name="reachable">Whether a call to this device could run now; it decides only what a refusal offers.</param>
    /// <param name="deviceTool">The tool works only on a device, so in a project too it goes to the selected one.</param>
    internal static NodeResolution Resolve(string? requested, Guid? defaultNodeId, string scope, NodeBook book, Func<NodeBookEntry, bool> reachable,
        bool deviceTool = false)
    {
        var available = AvailableNodes(defaultNodeId, scope, book, reachable);
        if (requested is null)
            return defaultNodeId is { } selected && (deviceTool || !NodeScopes.InProject(scope)) ? ForDevice(selected, book, available)
                : new(NodeTarget.Harness, null);
        var harness = string.Equals(requested, NodeTarget.HarnessName, StringComparison.OrdinalIgnoreCase);
        if (scope == NodeScopes.Fixed)
        {
            // A fixed conversation never learns of other devices, so the check precedes any lookup.
            var same = harness ? defaultNodeId is null
                : defaultNodeId is { } fixedNode && book.FindByName(requested)?.Id == fixedNode;
            if (!same)
                return new(null, NodeReceipts.NotPermitted(requested, available,
                    "This conversation's tools are fixed to one node, set in the web UI. Tell the user if another node is needed."));
            return defaultNodeId is { } node ? ForDevice(node, book, available) : new(NodeTarget.Harness, null);
        }
        if (harness) return new(NodeTarget.Harness, null);
        var named = book.FindByName(requested);
        // As above, the refusal does not say whether such a device exists.
        if (scope == NodeScopes.ProjectFixed && (named is null || named.Id != defaultNodeId))
            return new(null, NodeReceipts.NotPermitted(requested, available,
                "This conversation's channel binding allows only the nodes listed. Tell the user if another device is needed."));
        return named is null
            ? new(null, NodeReceipts.Unknown(requested, available, [.. book.Active.Select(device => device.Label).Except(available)]))
            : ForDevice(named.Id, book, available);
    }

    private static NodeResolution ForDevice(Guid deviceId, NodeBook book, IReadOnlyList<string> available)
    {
        var entry = book.Find(deviceId);
        if (entry is null || entry.Removed)
            return new(null, NodeReceipts.RegistrationRemoved(entry?.Label ?? deviceId.ToString("D"), available));
        return new(new(entry.Id, entry.Label), null);
    }

    // Only what the scope permits, so a fixed conversation learns nothing of other devices, and only what
    // answers now: the list in the prompt is from the run's start.
    internal static IReadOnlyList<string> AvailableNodes(Guid? defaultNodeId, string scope, NodeBook book, Func<NodeBookEntry, bool> reachable)
    {
        if (!NodeScopes.OneDevice(scope))
            return [NodeTarget.HarnessName, .. book.Active.Where(reachable).Select(device => device.Label)];
        if (defaultNodeId is null) return [NodeTarget.HarnessName];
        string[] selected = book.Find(defaultNodeId.Value) is { Removed: false } entry && reachable(entry) ? [entry.Label] : [];
        return scope == NodeScopes.ProjectFixed ? [NodeTarget.HarnessName, .. selected] : selected;
    }
}

/// <summary>
/// The section 17.4 receipt: a normal failed tool result delivered to the model, which decides what to
/// do. <see cref="Executed"/> is what says whether repeating the call is safe.
/// </summary>
internal sealed record NodeReceipt(
    string Status,
    string Code,
    string Node,
    JsonNode Executed,
    bool Retryable,
    DateTimeOffset? LastSeen,
    IReadOnlyList<string> AvailableNodes,
    string Error,
    JsonObject? Partial = null,
    JsonObject? Confirmation = null)
{
    internal const int MaximumErrorLength = 1_000;

    internal string Content()
    {
        var payload = new JsonObject
        {
            ["status"] = Status,
            ["code"] = Code,
            ["node"] = Node,
            ["executed"] = Executed.DeepClone(),
            ["retryable"] = Retryable
        };
        if (LastSeen is { } seen) payload["last_seen"] = seen.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ", System.Globalization.CultureInfo.InvariantCulture);
        payload["available_nodes"] = new JsonArray(AvailableNodes.Select(node => (JsonNode)JsonValue.Create(node)).ToArray());
        payload["error"] = TextBounds.BoundDiagnostic(Error, MaximumErrorLength);
        if (Partial is not null) payload["partial"] = Partial.DeepClone();
        if (Confirmation is not null) payload["confirmation"] = Confirmation.DeepClone();
        return payload.ToJsonString(ModelInputJson.Options);
    }
}

internal static class NodeReceipts
{
    internal const string Unavailable = "node_unavailable";
    internal const string Refused = "refused";
    internal const string OutcomeUnknown = "outcome_unknown";
    internal const string DeviceError = "node_error";

    private static readonly JsonNode NotExecuted = JsonValue.Create(false);
    private static readonly JsonNode UnknownExecuted = JsonValue.Create("unknown");

    // Temporary states only; the second group of section 17.4 cannot be fixed by waiting.
    internal static bool RetryableByCode(string code) => code is
        NodeErrors.DeviceOffline or CompanionProtocol.Errors.DesktopBusy or CompanionProtocol.Errors.DeviceUpdating
        or CompanionProtocol.Errors.IdentityConflict or CompanionProtocol.Errors.Overload;

    internal static NodeReceipt NotPermitted(string requested, IReadOnlyList<string> available, string guidance) => new(
        Refused, NodeErrors.NodeNotPermitted, requested, NotExecuted, false, null, available,
        $"Node {requested} is not permitted here; nothing was run. {guidance}");

    internal static NodeReceipt Unknown(string requested, IReadOnlyList<string> available, IReadOnlyList<string> away) => new(
        Refused, NodeErrors.NodeUnknown, requested, NotExecuted, false, null, available,
        $"There is no node called {requested}; nothing was run. Use one of the available nodes, or tell the user the owner must enroll it."
        + (away.Count > 0 ? $" Enrolled but not reachable now: {string.Join(", ", away)}." : ""));

    internal static NodeReceipt Required(string tool, IReadOnlyList<string> available) => new(
        Refused, NodeErrors.NodeRequired, NodeTarget.HarnessName, NotExecuted, false, null, available,
        $"{tool} works on a device, and this call resolved to Harness; nothing was run. Name a device with node, or tell the user the owner must select one.");

    internal static NodeReceipt RegistrationRemoved(string node, IReadOnlyList<string> available) => new(
        Unavailable, CompanionProtocol.Errors.RegistrationRemoved, node, NotExecuted, false, null, available,
        $"Node {node} was removed from Harness; nothing was run, and nothing ran anywhere else. The owner must select another node in the web UI (the conversation's, its channel binding's or its scheduled job's node). Tell the user.");

    internal static NodeReceipt Offline(string node, DateTimeOffset? lastSeen, DateTimeOffset now, IReadOnlyList<string> available) => new(
        Unavailable, NodeErrors.DeviceOffline, node, NotExecuted, true, lastSeen, available,
        $"Node {node} is offline{(lastSeen is { } seen ? $", last seen {Ago(now - seen)}" : "")}. Nothing was run. Tell the user, try again later, or use another permitted node.");

    internal static NodeReceipt Stopped(string node, IReadOnlyList<string> available) => new(
        Unavailable, CompanionProtocol.Errors.DeviceStoppedByUser, node, NotExecuted, false, null, available,
        $"A person chose Stop Agent on {node}, on purpose, and nothing was run. Only they can resume it there. Tell them, and do not try another route to that computer.");

    internal static NodeReceipt Updating(string node, DateTimeOffset? lastSeen, IReadOnlyList<string> available) => new(
        Unavailable, CompanionProtocol.Errors.DeviceUpdating, node, NotExecuted, true, lastSeen, available,
        $"Node {node} is installing an update; nothing was run. Try again shortly, or use another permitted node.");

    internal static NodeReceipt AccountDisabled(string node, IReadOnlyList<string> available) => new(
        Unavailable, NodeErrors.AccountDisabled, node, NotExecuted, false, null, available,
        $"The account that owns node {node} is disabled; nothing was run. Tell the user.");

    /// <summary>Another agent of the same conversation went on using the desktop for the whole wait (<see cref="DesktopTurns"/>).</summary>
    internal static NodeReceipt DesktopTaken(string node, TimeSpan waited, IReadOnlyList<string> available) => new(
        Unavailable, CompanionProtocol.Errors.DesktopBusy, node, NotExecuted, true, null, available,
        $"Another agent of this conversation is using the desktop of {node}. Harness waited {waited.TotalSeconds:0} seconds for it and ran nothing. Do other work, and try again later.");

    internal static NodeReceipt CapabilityMissing(string node, string capability, IReadOnlyList<string> available) => new(
        Unavailable, CompanionProtocol.Errors.CapabilityMissing, node, NotExecuted, false, null, available,
        $"Node {node} does not offer {capability}; nothing was run. It may lack the permission or a desktop session; the owner must fix that on that computer. Tell the user.");

    internal static NodeReceipt Refusal(string node, string code, string message, IReadOnlyList<string> available) => new(
        Refused, code, node, NotExecuted, false, null, available, message);

    internal static NodeReceipt Unknown(string node, string method, IReadOnlyList<string> available, DateTimeOffset? lastSeen = null) => new(
        OutcomeUnknown, CompanionProtocol.Errors.OutcomeUnknown, node, UnknownExecuted, false, lastSeen, available,
        $"Harness has no result for {method} on {node}: it may or may not have run. Harness will not repeat it. Inspect the device's state before assuming either way, or tell the user.");

    /// <summary>What a device reported, in the same shape, with its own may-have-executed fact.</summary>
    internal static NodeReceipt FromDevice(string node, CompanionErrorBody error, IReadOnlyList<string> available,
        DateTimeOffset? lastSeen = null)
    {
        var code = error.Code;
        var status = code == CompanionProtocol.Errors.OutcomeUnknown ? OutcomeUnknown
            : code is CompanionProtocol.Errors.DesktopBusy or CompanionProtocol.Errors.DeviceUpdating
                or CompanionProtocol.Errors.DeviceStoppedByUser or CompanionProtocol.Errors.CapabilityMissing
                or CompanionProtocol.Errors.PermissionRequired or CompanionProtocol.Errors.IdentityConflict
                or CompanionProtocol.Errors.Overload or NodeErrors.DeviceOffline or CompanionProtocol.Errors.RegistrationRemoved
                or NodeErrors.AccountDisabled
                ? Unavailable : DeviceError;
        var message = code switch
        {
            CompanionProtocol.Errors.DeviceStoppedByUser =>
                $"A person chose Stop Agent on {node}, on purpose. Only they can resume it there. Tell them, and do not try another route to that computer. Device said: {error.Message}",
            CompanionProtocol.Errors.PermissionRequired =>
                $"Node {node} needs a permission only its user can grant. Tell the user. Device said: {error.Message}",
            CompanionProtocol.Errors.CapabilityMissing =>
                $"Node {node} cannot do this. The owner must fix that on that computer. Tell the user. Device said: {error.Message}",
            _ => $"Node {node}: {error.Message}"
        };
        var unknown = code == CompanionProtocol.Errors.OutcomeUnknown || error.MayHaveExecuted;
        if (unknown) message += " It may have had an effect: inspect first and do not assume either way.";
        return new(status, code, node, unknown ? UnknownExecuted : NotExecuted,
            RetryableByCode(code) || error.Retryable && code is not (CompanionProtocol.Errors.DeviceStoppedByUser
                or CompanionProtocol.Errors.RegistrationRemoved or NodeErrors.NodeNotPermitted or NodeErrors.NodeRequired
                or NodeErrors.NodeUnknown or CompanionProtocol.Errors.CapabilityMissing or CompanionProtocol.Errors.PermissionRequired
                or NodeErrors.AccountDisabled),
            lastSeen, available, message);
    }

    private static string Ago(TimeSpan elapsed) =>
        elapsed < TimeSpan.FromMinutes(1) ? $"{Math.Max(0, (int)elapsed.TotalSeconds)} seconds ago"
        : elapsed < TimeSpan.FromHours(1) ? $"{(int)elapsed.TotalMinutes} minutes ago"
        : elapsed < TimeSpan.FromDays(2) ? $"{(int)elapsed.TotalHours} hours ago"
        : $"{(int)elapsed.TotalDays} days ago";

    /// <summary>Names the node on a Harness-produced refusal (deny rules, Plan mode), which a device target also gets.</summary>
    internal static string WithNode(string content, string node)
    {
        var payload = JsonNode.Parse(content)?.AsObject()
            ?? throw new InvalidOperationException("A tool policy refusal is not a JSON object.");
        payload["node"] = node;
        return payload.ToJsonString(ModelInputJson.Options);
    }
}

/// <summary>Reads one owner's device list for routing: a run's or a request's account, never an ambient one.</summary>
internal interface INodeBookSource
{
    Task<NodeBook> ReadAsync(Guid ownerUserId, CancellationToken cancellationToken);
}

internal sealed class CompanionNodeBookSource(CompanionDeviceStore devices) : INodeBookSource
{
    public async Task<NodeBook> ReadAsync(Guid ownerUserId, CancellationToken cancellationToken) =>
        FromRows(await devices.ListDevicesAsync(ownerUserId, includeRevoked: true, cancellationToken));

    /// <summary>The book of an owner's whole device list, revoked included, as <see cref="ReadAsync"/> reads it.</summary>
    internal static NodeBook FromRows(IReadOnlyList<CompanionDevice> rows)
    {
        var labels = CompanionDeviceManagement.NodeLabels(rows);
        return new(rows.Where(device => device.State != "pending")
            .Select(device => new NodeBookEntry(device.Id, labels[device.Id], device.State, device.LastSeenAt, device.UpdateState))
            .ToArray());
    }
}

/// <summary>Database reads for node selection that work on a connection the caller already holds.</summary>
internal static class NodeSelectionStore
{
    /// <summary>
    /// The catalog rule (specification 17.1): a conversation held to one node has node tools when that node
    /// is a device; any other conversation has them when an active device exists. Pending setups do
    /// not count, so an abandoned one changes nothing.
    /// </summary>
    internal static async Task<bool> HasNodeToolsAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, Guid ownerUserId,
        Guid? defaultNodeId, string scope, CancellationToken cancellationToken)
    {
        if (NodeScopes.OneDevice(scope)) return defaultNodeId is not null;
        await using var command = new NpgsqlCommand(
            "SELECT EXISTS (SELECT 1 FROM companion_devices WHERE owner_user_id=@owner AND state='active');", connection, transaction);
        command.Parameters.AddWithValue("owner", ownerUserId);
        return await command.ExecuteScalarAsync(cancellationToken) is true;
    }

    /// <summary>The run's snapshot when it has one, otherwise the conversation's latest run's, otherwise the current selection.</summary>
    internal static async Task<(Guid? DefaultNodeId, string Scope)> ReadSnapshotAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction,
        Guid ownerUserId, Guid conversationId, Guid? runId, CancellationToken cancellationToken)
    {
        await using (var command = new NpgsqlCommand("""
            SELECT default_node_id, node_scope FROM runs
            WHERE owner_user_id=@owner AND conversation_id=@conversation AND node_scope IS NOT NULL
              AND (@run::uuid IS NULL OR id=@run)
            ORDER BY started_at DESC NULLS LAST, id DESC LIMIT 1;
            """, connection, transaction))
        {
            command.Parameters.AddWithValue("owner", ownerUserId);
            command.Parameters.AddWithValue("conversation", conversationId);
            command.Parameters.Add("run", NpgsqlTypes.NpgsqlDbType.Uuid).Value = (object?)runId ?? DBNull.Value;
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
                return (reader.IsDBNull(0) ? null : reader.GetGuid(0), reader.GetString(1));
        }
        await using var live = new NpgsqlCommand(
            "SELECT node_id, scope FROM harness_node_selection(@owner, @conversation);", connection, transaction);
        live.Parameters.AddWithValue("owner", ownerUserId);
        live.Parameters.AddWithValue("conversation", conversationId);
        await using var result = await live.ExecuteReaderAsync(cancellationToken);
        return await result.ReadAsync(cancellationToken)
            ? (result.IsDBNull(0) ? null : result.GetGuid(0), result.GetString(1))
            : (null, NodeScopes.AnyDevice);
    }
}
