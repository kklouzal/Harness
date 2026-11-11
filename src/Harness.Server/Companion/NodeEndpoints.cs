using System.Text.Json;
using System.Text.Json.Serialization;
using Npgsql;

/// <summary>One node as the web UI shows it (docs/api.md#nodes). <c>Id</c> null is Harness.</summary>
internal sealed record NodeSummary(
    Guid? Id, string Kind, string Label, string State, bool Online, bool AgentStopped, bool Updating, bool Removed,
    DateTimeOffset? LastSeenAt, string? Platform, IReadOnlyList<string> Capabilities, CompanionDesktopReadiness? Desktop);

/// <summary>
/// A <c>nodeId</c> field that tells omitted (keep it) from null (Harness). Absent, the default value has
/// <see cref="Set"/> false; present, the converter runs, including for JSON null.
/// </summary>
[JsonConverter(typeof(NodeSelectionFieldConverter))]
internal readonly record struct NodeSelectionField(bool Set, Guid? Id);

internal sealed class NodeSelectionFieldConverter : JsonConverter<NodeSelectionField>
{
    public override bool HandleNull => true;

    public override NodeSelectionField Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Null) return new(true, null);
        if (reader.TokenType == JsonTokenType.String && reader.TryGetGuid(out var id) && id != Guid.Empty) return new(true, id);
        throw new JsonException("nodeId must be a device ID, or null for Harness.");
    }

    public override void Write(Utf8JsonWriter writer, NodeSelectionField value, JsonSerializerOptions options)
    {
        if (value.Id is { } id) writer.WriteStringValue(id);
        else writer.WriteNullValue();
    }
}

/// <summary>Node summaries and selection checks for the owner routes.</summary>
internal sealed class NodeDirectory(INodeBookSource books, CompanionDeviceStore devices, ICompanionDeviceRouter router)
{
    internal static readonly NodeSummary Harness = new(null, "harness", "Harness", "active", true, false, false, false, null, null, [], null);

    internal async Task<IReadOnlyDictionary<Guid, NodeSummary>> ReadAsync(Guid ownerUserId, CancellationToken cancellationToken)
    {
        // One read: the book is built from the same rows.
        var list = await devices.ListDevicesAsync(ownerUserId, includeRevoked: true, cancellationToken);
        var book = CompanionNodeBookSource.FromRows(list);
        var rows = list.ToDictionary(device => device.Id);
        var summaries = new Dictionary<Guid, NodeSummary>();
        foreach (var entry in book.Devices)
        {
            var presence = router.GetPresence(entry.Id);
            rows.TryGetValue(entry.Id, out var row);
            summaries[entry.Id] = new(entry.Id, "device", entry.Label, entry.State, presence is not null,
                presence?.AgentStopped ?? row?.AgentStopped ?? false, entry.Updating, entry.Removed, entry.LastSeenAt, row?.Platform,
                presence?.Capabilities ?? [], presence?.Desktop);
        }
        return summaries;
    }

    /// <summary>A selection's summary: Harness for null, and removed for a device no longer in the book.</summary>
    internal static NodeSummary Summary(Guid? nodeId, IReadOnlyDictionary<Guid, NodeSummary> summaries) => nodeId is not { } id ? Harness
        : summaries.GetValueOrDefault(id) ?? new(id, "device", id.ToString("D")[..8], "revoked", false, false, false, true, null, null, [], null);

    /// <summary>
    /// A new selection must be this owner's active device; another owner's is the same as none at all.
    /// Repeating the current one, even if revoked, changes nothing.
    /// </summary>
    internal async Task<(string Code, string Message)?> ValidateSelectionAsync(Guid ownerUserId, Guid? requested, Guid? current, CancellationToken cancellationToken)
    {
        if (requested is not { } id || id == current) return null;
        var book = await books.ReadAsync(ownerUserId, cancellationToken);
        var entry = book.Find(id);
        return entry is null ? (NodeErrors.NodeUnknown, "That device does not exist.")
            : entry.Removed ? ("node_removed", "That device was removed from Harness and cannot be selected.")
            : null;
    }
}

internal static class NodeEndpoints
{
    internal sealed record NodeSelectionRequest([property: JsonRequired] NodeSelectionField NodeId);

    internal static void MapNodes(this WebApplication app)
    {
        app.MapGet("/api/nodes", ListAsync);
        app.MapGet("/api/conversations/{conversationId:guid}/node-selection", ReadSelectionAsync);
        app.MapPut("/api/conversations/{conversationId:guid}/node-selection", SaveSelectionAsync);
    }

    private static async Task<IResult> ListAsync(HttpRequest request, CurrentIdentity identity, NodeDirectory nodes, CancellationToken cancellationToken)
    {
        var included = request.Query["include"];
        if (included.Count > 16) return Results.BadRequest(new { error = "include may name at most 16 devices." });
        var ids = new HashSet<Guid>();
        foreach (var value in included)
        {
            if (!Guid.TryParse(value, out var id)) return Results.BadRequest(new { error = "include must be device IDs." });
            ids.Add(id);
        }
        var summaries = await nodes.ReadAsync(identity.User.Id, cancellationToken);
        var active = summaries.Values.Where(node => !node.Removed).OrderBy(node => node.Label, StringComparer.OrdinalIgnoreCase).ToArray();
        var extra = summaries.Values.Where(node => node.Removed && ids.Contains(node.Id!.Value)).OrderBy(node => node.Label, StringComparer.OrdinalIgnoreCase);
        return Results.Ok(new { nodes = new[] { NodeDirectory.Harness }.Concat(active).Concat(extra).ToArray(), hasActiveDevice = active.Length > 0 });
    }

    private sealed record SelectionFacts(string Source, Guid? NodeId, string Scope, bool MultiUser);

    // The first matching row of the resolution table (specification 17.2).
    private static async Task<SelectionFacts?> ReadFactsAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, Guid owner, Guid conversation, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"""
            SELECT CASE
                     WHEN EXISTS (SELECT 1 FROM team_members t WHERE t.conversation_id=c.id) THEN 'subagent'
                     WHEN EXISTS (SELECT 1 FROM coding_conversations cc WHERE cc.conversation_id=c.id) THEN 'coding'
                     WHEN EXISTS (SELECT 1 FROM channel_bindings b WHERE b.conversation_id=c.id AND b.owner_user_id=c.owner_user_id)
                       OR EXISTS (SELECT 1 FROM channel_binding_subconversations sc WHERE sc.conversation_id=c.id AND sc.owner_user_id=c.owner_user_id) THEN 'binding'
                     WHEN EXISTS (SELECT 1 FROM cron_jobs j WHERE j.conversation_id=c.id AND j.owner_user_id=c.owner_user_id) THEN 'cron'
                     ELSE 'web' END,
                   selection.node_id, selection.scope, harness_multi_user_conversation(c.owner_user_id, c.id)
            FROM conversations c CROSS JOIN LATERAL harness_node_selection(c.owner_user_id, c.id) selection
            WHERE c.id=@conversation AND c.owner_user_id=@owner{(transaction is null ? "" : " FOR UPDATE OF c")};
            """, connection, transaction);
        command.Parameters.AddWithValue("conversation", conversation);
        command.Parameters.AddWithValue("owner", owner);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new(reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetGuid(1), reader.GetString(2), !reader.IsDBNull(3) && reader.GetBoolean(3))
            : null;
    }

    private static async Task<object> ViewAsync(Guid ownerUserId, Guid conversationId, SelectionFacts facts, NodeDirectory nodes, CancellationToken cancellationToken)
    {
        var summaries = await nodes.ReadAsync(ownerUserId, cancellationToken);
        var active = summaries.Values.Where(node => !node.Removed).OrderBy(node => node.Label, StringComparer.OrdinalIgnoreCase).ToList();
        var selected = NodeDirectory.Summary(facts.NodeId, summaries);
        var options = new List<NodeSummary> { NodeDirectory.Harness };
        options.AddRange(active);
        if (selected.Removed) options.Add(selected);
        return new
        {
            conversationId,
            source = facts.Source,
            editable = facts.Source == "web",
            reason = facts.Source switch
            {
                "binding" => "This conversation follows its channel binding. Change it in that binding's settings.",
                "cron" => "This conversation belongs to a scheduled job. Change it in that job's settings.",
                "coding" => "Coding conversations stay on Harness in this release, because their worktree and git tools live there.",
                "subagent" => "A subagent follows its parent conversation.",
                _ => null
            },
            hidden = active.Count == 0 && facts.NodeId is null,
            scope = facts.Scope,
            nodeId = facts.NodeId,
            node = selected,
            options
        };
    }

    private static async Task<IResult> ReadSelectionAsync(Guid conversationId, IConfiguration configuration, CurrentIdentity identity, NodeDirectory nodes, CancellationToken cancellationToken)
    {
        SelectionFacts? facts;
        await using (var scope = await OwnerDb.ScopeAsync(ConnectionStringOf(configuration), identity.User.Id, cancellationToken))
            facts = await ReadFactsAsync(scope.Connection, null, identity.User.Id, conversationId, cancellationToken);
        return facts is null ? ApiErrors.NotFound("conversation") : Results.Ok(await ViewAsync(identity.User.Id, conversationId, facts, nodes, cancellationToken));
    }

    private static string ConnectionStringOf(IConfiguration configuration) =>
        ConfigurationValue.Required(configuration.GetConnectionString("Postgres"), "ConnectionStrings:Postgres");

    private static IResult Error(int status, string code, string error) => Results.Json(new { error, code }, statusCode: status);

    private static async Task<IResult> SaveSelectionAsync(Guid conversationId, NodeSelectionRequest request, IConfiguration configuration, CurrentIdentity identity,
        NodeDirectory nodes, AssistantDeltaBroadcaster broadcaster, CancellationToken cancellationToken)
    {
        await using var work = await OwnerDb.BeginAsync(ConnectionStringOf(configuration), identity.User.Id, cancellationToken);
        var (connection, transaction) = (work.Connection, work.Transaction);
        var facts = await ReadFactsAsync(connection, transaction, identity.User.Id, conversationId, cancellationToken);
        if (facts is null) return ApiErrors.NotFound("conversation");
        if (facts.Source != "web")
            return Error(StatusCodes.Status409Conflict, "node_selection_fixed", "This conversation's node cannot be changed here.");
        var requested = request.NodeId.Id;
        if (requested != facts.NodeId)
        {
            if (await nodes.ValidateSelectionAsync(identity.User.Id, requested, facts.NodeId, cancellationToken) is { } invalid)
                return Error(invalid.Code == NodeErrors.NodeUnknown ? StatusCodes.Status404NotFound : StatusCodes.Status409Conflict, invalid.Code, invalid.Message);
            await using (var active = new NpgsqlCommand(
                "SELECT EXISTS(SELECT 1 FROM runs WHERE conversation_id=@conversation AND owner_user_id=@owner AND status IN ('queued','running'));", connection, transaction))
            {
                active.Parameters.AddWithValue("conversation", conversationId);
                active.Parameters.AddWithValue("owner", identity.User.Id);
                if ((bool)(await active.ExecuteScalarAsync(cancellationToken))!)
                    return Error(StatusCodes.Status409Conflict, "conversation_busy", "Conversation has queued or running work.");
            }
            await using var update = new NpgsqlCommand("UPDATE conversations SET default_node_id=@node WHERE id=@conversation AND owner_user_id=@owner;", connection, transaction);
            update.Parameters.Add("node", NpgsqlTypes.NpgsqlDbType.Uuid).Value = (object?)requested ?? DBNull.Value;
            update.Parameters.AddWithValue("conversation", conversationId);
            update.Parameters.AddWithValue("owner", identity.User.Id);
            await update.ExecuteNonQueryAsync(cancellationToken);
        }
        await work.CommitAsync(cancellationToken);
        broadcaster.NotifyDurableStateChanged(identity.User.Id, conversationId);
        return Results.Ok(await ViewAsync(identity.User.Id, conversationId, facts with { NodeId = requested }, nodes, cancellationToken));
    }
}
